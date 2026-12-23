using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace YouTubeMusicNative.Player;

/// <summary>What mpv's audio decoder is producing right now: codec name, sample rate (Hz) and sample format (s16, s32, float…).</summary>
public sealed record MpvAudioInfo(string? Codec, int? SampleRate, string? SampleFormat);

/// <summary>
/// Audio-only libmpv wrapper. Stream URLs are resolved by mpv's built-in ytdl hook (yt-dlp).
/// All events are raised on the mpv event thread; subscribers must marshal to the UI thread.
/// </summary>
public sealed class MpvPlayer : IDisposable
{
    private const ulong ObsTimePos = 1, ObsDuration = 2, ObsPause = 3, ObsVolume = 4, ObsBuffering = 5;
    private const ulong ObsAudioCodec = 6, ObsAudioSampleRate = 7, ObsAudioSampleFormat = 8;

    private readonly IntPtr _ctx;
    private readonly Thread _eventThread;
    private volatile bool _disposed;
    private string? _audioCodec;
    private int? _audioSampleRate;
    private string? _audioSampleFormat;
    private MpvAudioInfo? _lastAudioInfo;

    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<double>? VolumeChanged;
    public event Action<bool>? BufferingChanged;
    public event Action? FileLoaded;
    /// <summary>Raised when a track ends on its own (EOF) or fails; not raised when replaced or stopped.</summary>
    public event Action<bool /*error*/>? TrackEnded;
    public event Action<string>? Log;
    /// <summary>What the audio decoder is actually producing (codec, sample rate, sample format). Event thread.</summary>
    public event Action<MpvAudioInfo>? AudioInfoChanged;

    public MpvPlayer(string ytdlpPath)
    {
        _ctx = MpvNative.Create();
        if (_ctx == IntPtr.Zero)
            throw new InvalidOperationException("mpv_create failed");

        // Audio only, small buffers, no config files or UI.
        Opt("config", "no");
        Opt("terminal", "no");
        Opt("video", "no");
        Opt("vid", "no");
        Opt("audio-display", "no");
        Opt("osc", "no");
        Opt("input-default-bindings", "no");
        Opt("idle", "yes");
        Opt("cache", "yes");
        // ~3 MiB ahead is still a couple of minutes of opus audio; a bigger buffer only costs memory.
        Opt("demuxer-max-bytes", "3MiB");
        Opt("demuxer-max-back-bytes", "1MiB");
        Opt("ytdl", "yes");
        Opt("ytdl-format", "bestaudio[acodec=opus]/bestaudio/best");
        // all_formats=no: newer mpv builds default to stitching *every* format (incl. video and HLS) into one
        // EDL timeline, which is unseekable (seeks jump to the end) and breaks if any one format 403s.
        // We only want the single selected audio stream.
        Opt("script-opts", "ytdl_hook-ytdl_path=" + Quote(ytdlpPath) + ",ytdl_hook-all_formats=no");
        Opt("audio-client-name", "YouTube Music Native");

        Check(MpvNative.Initialize(_ctx), "mpv_initialize");

        // YTMN_MPV_LOG=v (or debug) turns on verbose mpv logging into mpv.log for troubleshooting.
        MpvNative.RequestLogMessages(_ctx, Environment.GetEnvironmentVariable("YTMN_MPV_LOG") ?? "warn");
        MpvNative.ObserveProperty(_ctx, ObsTimePos, "time-pos", MpvFormat.Double);
        MpvNative.ObserveProperty(_ctx, ObsDuration, "duration", MpvFormat.Double);
        MpvNative.ObserveProperty(_ctx, ObsPause, "pause", MpvFormat.Flag);
        MpvNative.ObserveProperty(_ctx, ObsVolume, "volume", MpvFormat.Double);
        MpvNative.ObserveProperty(_ctx, ObsBuffering, "paused-for-cache", MpvFormat.Flag);
        // The codec badge: what is really decoding, not what we asked for.
        MpvNative.ObserveProperty(_ctx, ObsAudioCodec, "audio-codec-name", MpvFormat.String);
        MpvNative.ObserveProperty(_ctx, ObsAudioSampleRate, "audio-params/samplerate", MpvFormat.Int64);
        MpvNative.ObserveProperty(_ctx, ObsAudioSampleFormat, "audio-params/format", MpvFormat.String);

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
        _eventThread.Start();
    }

    /// <summary>Extra yt-dlp options (cookies file, JS runtime). Read by the ytdl hook on every load.</summary>
    public void SetYtdlOptions(string? cookiesFile, string? jsRuntime)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(cookiesFile) && File.Exists(cookiesFile))
            parts.Add("cookies=" + Quote(cookiesFile));
        if (!string.IsNullOrEmpty(jsRuntime))
            parts.Add("js-runtimes=" + Quote(jsRuntime));
        MpvNative.SetPropertyString(_ctx, "ytdl-raw-options", string.Join(",", parts));
    }

    /// <param name="startAt">Seconds to start from (resuming); 0 = the beginning.</param>
    public void PlayVideo(string videoId, double startAt = 0) =>
        PlayUrl("https://music.youtube.com/watch?v=" + videoId, startAt, null, viaYtdl: true);

    /// <summary>Plays any URL or local file directly. <paramref name="viaYtdl"/> lets mpv's yt-dlp hook resolve YouTube links.</summary>
    public void PlayUrl(string url, double startAt = 0, IReadOnlyDictionary<string, string>? headers = null, bool viaYtdl = false)
    {
        // "start" applies to every later file too, so always set it (to "none" when not resuming).
        MpvNative.SetPropertyString(_ctx, "start",
            startAt > 0 ? startAt.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "none");
        // A direct FLAC/stream URL from an addon is not a yt-dlp site: skip the extractor round trip.
        SetRuntimeOption("ytdl", viaYtdl ? "yes" : "no");
        SetRuntimeOption("http-header-fields", FormatHeaders(headers));
        Command("loadfile", url, "replace");
        SetPaused(false);
    }

    /// <summary>Sets an option through the property API, falling back to "options/…" for options not exposed as properties.</summary>
    private void SetRuntimeOption(string name, string value)
    {
        if (MpvNative.SetPropertyString(_ctx, name, value) != 0)
            MpvNative.SetPropertyString(_ctx, "options/" + name, value);
    }

    private static string FormatHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0) return "";
        var parts = new List<string>(headers.Count);
        foreach (var (name, value) in headers)
        {
            var cleanName = name.Replace("\r", "").Replace("\n", "").Trim();
            var cleanValue = value.Replace("\r", "").Replace("\n", "").Trim();
            if (cleanName.Length == 0 || cleanValue.Length == 0) continue;
            parts.Add(Quote($"{cleanName}: {cleanValue}"));
        }
        return string.Join(",", parts);
    }

    public void Stop() => Command("stop");

    public void SetPaused(bool paused) => MpvNative.SetPropertyString(_ctx, "pause", paused ? "yes" : "no");

    public void TogglePause() => Command("cycle", "pause");

    public void Seek(double seconds) =>
        Command("seek", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");

    public void SetVolume(double volume)
    {
        volume = Math.Clamp(volume, 0, 100);
        MpvNative.SetProperty(_ctx, "volume", MpvFormat.Double, ref volume);
    }

    private void Command(params string[] args)
    {
        var argv = MpvNative.AllocArgv(args);
        try
        {
            // Async so a slow loadfile never blocks the UI thread.
            int err = MpvNative.CommandAsync(_ctx, 0, argv);
            if (err < 0) Log?.Invoke($"command {args[0]} failed: {MpvNative.ErrorText(err)}");
        }
        finally
        {
            MpvNative.FreeArgv(argv, args.Length);
        }
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            var evPtr = MpvNative.WaitEvent(_ctx, -1);
            var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);
            try
            {
                switch (ev.EventId)
                {
                    case MpvEventId.Shutdown:
                        return;
                    case MpvEventId.PropertyChange:
                        OnPropertyChange(ev);
                        break;
                    case MpvEventId.FileLoaded:
                        ReadAudioParams();
                        FileLoaded?.Invoke();
                        break;
                    case MpvEventId.AudioReconfig:
                        ReadAudioParams();
                        break;
                    case MpvEventId.EndFile:
                        var end = Marshal.PtrToStructure<MpvEventEndFile>(ev.Data);
                        if (end.Reason == MpvEndFileReason.Eof)
                            TrackEnded?.Invoke(false);
                        else if (end.Reason == MpvEndFileReason.Error)
                        {
                            Log?.Invoke("playback error: " + MpvNative.ErrorText(end.Error));
                            TrackEnded?.Invoke(true);
                        }
                        break;
                    case MpvEventId.LogMessage:
                        var msg = Marshal.PtrToStructure<MpvEventLogMessage>(ev.Data);
                        var text = $"[{Marshal.PtrToStringUTF8(msg.Prefix)}] {Marshal.PtrToStringUTF8(msg.Text)?.TrimEnd()}";
                        Debug.WriteLine(text);
                        Log?.Invoke(text);
                        break;
                }
            }
            catch (Exception ex)
            {
                // Never let a subscriber exception kill the event thread.
                Debug.WriteLine("mpv event handler error: " + ex);
            }
        }
    }

    private void OnPropertyChange(MpvEvent ev)
    {
        var prop = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
        bool has = prop.Format != MpvFormat.None && prop.Data != IntPtr.Zero;
        switch (ev.ReplyUserdata)
        {
            case ObsTimePos:
                PositionChanged?.Invoke(has ? ReadDouble(prop.Data) : 0);
                break;
            case ObsDuration:
                DurationChanged?.Invoke(has ? ReadDouble(prop.Data) : 0);
                break;
            case ObsPause:
                if (has) PauseChanged?.Invoke(Marshal.ReadInt32(prop.Data) != 0);
                break;
            case ObsVolume:
                if (has) VolumeChanged?.Invoke(ReadDouble(prop.Data));
                break;
            case ObsBuffering:
                BufferingChanged?.Invoke(has && Marshal.ReadInt32(prop.Data) != 0);
                break;
            case ObsAudioCodec:
                _audioCodec = has ? ReadEventString(prop.Data) : null;
                RaiseAudioInfo();
                break;
            case ObsAudioSampleRate:
                _audioSampleRate = has ? (int)Math.Min(int.MaxValue, Marshal.ReadInt64(prop.Data)) : null;
                RaiseAudioInfo();
                break;
            case ObsAudioSampleFormat:
                _audioSampleFormat = has ? ReadEventString(prop.Data) : null;
                RaiseAudioInfo();
                break;
        }
    }

    /// <summary>
    /// A string property event's data points at a char* (the pointer to the string), not at the characters,
    /// so the pointer has to be dereferenced before reading it.
    /// </summary>
    private static string? ReadEventString(IntPtr data)
    {
        if (data == IntPtr.Zero) return null;
        var text = Marshal.ReadIntPtr(data);
        return text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(text);
    }

    private void RaiseAudioInfo()
    {
        var info = new MpvAudioInfo(_audioCodec, _audioSampleRate, _audioSampleFormat);
        if (info == _lastAudioInfo) return;
        _lastAudioInfo = info;
        AudioInfoChanged?.Invoke(info);
    }

    /// <summary>Event thread: re-reads the decoder's codec and audio params when a file starts or the audio chain reconfigures.</summary>
    private void ReadAudioParams()
    {
        var codecPtr = MpvNative.GetPropertyString(_ctx, "audio-codec-name");
        if (codecPtr != IntPtr.Zero)
        {
            try { _audioCodec = Marshal.PtrToStringUTF8(codecPtr); }
            finally { MpvNative.Free(codecPtr); }
        }
        if (MpvNative.GetProperty(_ctx, "audio-params/samplerate", MpvFormat.Int64, out long rate) == 0 && rate > 0)
            _audioSampleRate = (int)Math.Min(int.MaxValue, rate);
        var formatPtr = MpvNative.GetPropertyString(_ctx, "audio-params/format");
        if (formatPtr != IntPtr.Zero)
        {
            try { _audioSampleFormat = Marshal.PtrToStringUTF8(formatPtr); }
            finally { MpvNative.Free(formatPtr); }
        }
        RaiseAudioInfo();
    }

    private static double ReadDouble(IntPtr p) => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p));

    private void Opt(string name, string value)
    {
        int err = MpvNative.SetOptionString(_ctx, name, value);
        if (err < 0) Debug.WriteLine($"mpv option {name}={value} failed: {MpvNative.ErrorText(err)}");
    }

    private static void Check(int err, string what)
    {
        if (err < 0) throw new InvalidOperationException($"{what} failed: {MpvNative.ErrorText(err)}");
    }

    /// <summary>mpv "%len%value" quoting so commas/equals in paths survive key=value list parsing.</summary>
    private static string Quote(string value) => $"%{Encoding.UTF8.GetByteCount(value)}%{value}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MpvNative.Wakeup(_ctx);
        _eventThread.Join(TimeSpan.FromSeconds(2));
        MpvNative.TerminateDestroy(_ctx);
    }
}
