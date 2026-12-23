using System.Windows;
using System.Windows.Controls;

namespace YouTubeMusicNative.Views;

/// <summary>Small pill showing whether the current audio is OPUS (lossy) or FLAC (with bit depth / sample rate).</summary>
public partial class AudioFormatBadge : UserControl
{
    public static readonly DependencyProperty ShowDetailProperty = DependencyProperty.Register(
        nameof(ShowDetail), typeof(bool), typeof(AudioFormatBadge), new PropertyMetadata(true));

    /// <summary>Show the "16-bit · 44.1 kHz" part next to the codec name (off in the compact mini player).</summary>
    public bool ShowDetail
    {
        get => (bool)GetValue(ShowDetailProperty);
        set => SetValue(ShowDetailProperty, value);
    }

    public AudioFormatBadge() => InitializeComponent();
}
