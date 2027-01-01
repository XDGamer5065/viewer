using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SkiaSharp.Views.Desktop;
using Viewer.Models;
using Viewer.Services;

namespace Viewer;

public partial class MainWindow
{
    private const int MediaVisualizerBarCount = 64;
    private readonly List<Border> _mediaVisualizerBars = [];
    private DispatcherTimer? _mediaUiTimer;
    private bool _isUpdatingMediaTimeline;
    private bool _isUserScrubbingMedia;

    private void InitializeMediaUi()
    {
        _mediaUiTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _mediaUiTimer.Tick += MediaUiTimer_Tick;

        AudioVisualizerCanvas.Children.Clear();
        _mediaVisualizerBars.Clear();

        for (int i = 0; i < MediaVisualizerBarCount; i++)
        {
            var bar = new Border
            {
                Height = 3,
                Background = ThemeBrush("AccentBrush"),
                CornerRadius = new CornerRadius(3),
                Opacity = 0.85,
                IsHitTestVisible = false
            };
            _mediaVisualizerBars.Add(bar);
            AudioVisualizerCanvas.Children.Add(bar);
        }

        AudioVisualizerCanvas.SizeChanged += (_, _) => UpdateAudioVisualizer();
    }

    private void OpenMediaFile(ViewerTab tab, string path)
    {
        var session = new MediaPlaybackSession();
        tab.MediaSession = session;

        session.StateChanged += (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(tab.MediaSession, session) &&
                        ReferenceEquals(_activeTab, tab))
                        UpdateMediaPlayerUi(tab);
                });
            }
        };

        session.FrameAvailable += (_, _) =>
        {
            if (ReferenceEquals(tab.MediaSession, session) &&
                ReferenceEquals(_activeTab, tab) &&
                VideoSurface.IsVisible)
                VideoSurface.InvalidateVisual();
        };

        session.Faulted += (_, exception) =>
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(tab.MediaSession, session))
                        return;

                    DisposeMediaSession(tab);
                    SetTabView(tab, "Media playback failed", exception.Message, true);
                });
            }
        };

        try
        {
            session.Open(path);

            tab.Message = string.Empty;
            tab.Status = null;
            tab.StatusIsError = false;

            if (ReferenceEquals(_activeTab, tab))
                RenderActiveTab();

            session.Play();

            if (ReferenceEquals(_activeTab, tab))
                UpdateMediaPlayerUi(tab);
        }
        catch (Exception exception)
        {
            DisposeMediaSession(tab);
            SetTabView(tab, "Unable to play this media file", exception.Message, true);
        }
    }

    private void DisposeMediaSession(ViewerTab tab)
    {
        MediaPlaybackSession? session = tab.MediaSession;
        if (session is null)
            return;

        tab.MediaSession = null;
        session.Dispose();

        if (ReferenceEquals(_activeTab, tab))
        {
            _mediaUiTimer?.Stop();
            MediaTimelineSlider.IsEnabled = false;
            MediaPlayPauseButton.IsEnabled = false;
            MediaStopButton.IsEnabled = false;
        }
    }

    private void UpdateMediaPlayerUi(ViewerTab tab)
    {
        MediaPlaybackSession? session = tab.MediaSession;
        if (session is null || !ReferenceEquals(_activeTab, tab))
        {
            _mediaUiTimer?.Stop();
            return;
        }

        MediaTitleText.Text = Path.GetFileName(session.SourcePath);
        VideoSurface.Visibility = session.HasVideo ? Visibility.Visible : Visibility.Collapsed;
        AudioVisualizerCanvas.Visibility = session.HasVideo ? Visibility.Collapsed : Visibility.Visible;

        MediaPlayPauseButton.IsEnabled = true;
        MediaStopButton.IsEnabled = true;
        MediaTimelineSlider.IsEnabled = session.CanSeek && session.Duration.TotalSeconds > 0;
        MediaVolumeSlider.IsEnabled = session.HasAudio;
        MediaVolumeSlider.Value = session.Volume;

        _isUpdatingMediaTimeline = true;
        try
        {
            MediaTimelineSlider.Maximum = Math.Max(1, session.Duration.TotalSeconds);
            MediaTimelineSlider.Value = Math.Clamp(
                session.Position.TotalSeconds,
                MediaTimelineSlider.Minimum,
                MediaTimelineSlider.Maximum);
        }
        finally
        {
            _isUpdatingMediaTimeline = false;
        }

        MediaTimeText.Text = $"{FormatMediaTime(session.Position)} / {FormatMediaTime(session.Duration)}";
        MediaPlayPauseGlyph.Data = Geometry.Parse(
            session.IsPlaying
                ? "M 3,2 H 6 V 14 H 3 Z M 10,2 H 13 V 14 H 10 Z"
                : "M 4,2 L 14,8 L 4,14 Z");

        if (!_mediaUiTimer!.IsEnabled)
            _mediaUiTimer.Start();

        if (session.HasVideo)
            VideoSurface.InvalidateVisual();
        else
            UpdateAudioVisualizer();
    }

    private void MediaUiTimer_Tick(object? sender, EventArgs e)
    {
        if (_activeTab?.MediaSession is not { } session)
        {
            _mediaUiTimer?.Stop();
            return;
        }

        if (!_isUserScrubbingMedia)
        {
            _isUpdatingMediaTimeline = true;
            try
            {
                MediaTimelineSlider.Maximum = Math.Max(1, session.Duration.TotalSeconds);
                MediaTimelineSlider.Value = Math.Clamp(
                    session.Position.TotalSeconds,
                    MediaTimelineSlider.Minimum,
                    MediaTimelineSlider.Maximum);
            }
            finally
            {
                _isUpdatingMediaTimeline = false;
            }
        }

        MediaTimeText.Text = $"{FormatMediaTime(session.Position)} / {FormatMediaTime(session.Duration)}";
        MediaPlayPauseGlyph.Data = Geometry.Parse(
            session.IsPlaying
                ? "M 3,2 H 6 V 14 H 3 Z M 10,2 H 13 V 14 H 10 Z"
                : "M 4,2 L 14,8 L 4,14 Z");

        if (!session.HasVideo)
            UpdateAudioVisualizer();
    }

    private void UpdateAudioVisualizer()
    {
        if (_activeTab?.MediaSession is not { HasVideo: false } session)
            return;

        double width = AudioVisualizerCanvas.ActualWidth;
        double height = AudioVisualizerCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        float[] levels = session.GetVisualizerLevels();
        double gap = 4;
        double barWidth = Math.Max(2, (width - gap * (MediaVisualizerBarCount - 1)) / MediaVisualizerBarCount);
        double totalWidth = barWidth * MediaVisualizerBarCount + gap * (MediaVisualizerBarCount - 1);
        double left = Math.Max(0, (width - totalWidth) / 2);
        double baseline = height * 0.82;
        double maxBarHeight = height * 0.58;

        for (int i = 0; i < _mediaVisualizerBars.Count; i++)
        {
            double normalized = i < levels.Length ? levels[i] : 0;
            double barHeight = Math.Max(3, 3 + normalized * maxBarHeight);
            Border bar = _mediaVisualizerBars[i];
            bar.Width = barWidth;
            bar.Height = barHeight;
            bar.Opacity = 0.35 + normalized * 0.65;
            Canvas.SetLeft(bar, left + i * (barWidth + gap));
            Canvas.SetTop(bar, baseline - barHeight);
        }
    }

    private void VideoSurface_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        if (_activeTab?.MediaSession is { HasVideo: true } session)
            session.DrawVideoFrame(e.Surface.Canvas);
        else
            e.Surface.Canvas.Clear(SkiaSharp.SKColors.Black);
    }

    private void MediaPlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.MediaSession is not { } session)
            return;

        try
        {
            if (session.IsPlaying)
                session.Pause();
            else
                session.Play();

            UpdateMediaPlayerUi(_activeTab);
        }
        catch (Exception exception)
        {
            SetTabView(_activeTab, "Media playback failed", exception.Message, true);
        }
    }

    private void MediaStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.MediaSession is not { } session)
            return;

        try
        {
            session.Stop();
            UpdateMediaPlayerUi(_activeTab);
        }
        catch (Exception exception)
        {
            SetTabView(_activeTab, "Media playback failed", exception.Message, true);
        }
    }

    private void MediaTimelineSlider_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _isUserScrubbingMedia = true;
    }

    private void MediaTimelineSlider_PreviewMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_isUserScrubbingMedia)
            return;

        _isUserScrubbingMedia = false;
        if (_activeTab?.MediaSession is { CanSeek: true } session)
        {
            try
            {
                session.Seek(TimeSpan.FromSeconds(MediaTimelineSlider.Value));
            }
            catch (Exception exception)
            {
                SetTabView(_activeTab, "Unable to seek in this media file", exception.Message, true);
            }
        }
    }

    private void MediaTimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingMediaTimeline || !_isUserScrubbingMedia)
            return;

        if (_activeTab?.MediaSession is { } session)
            MediaTimeText.Text = $"{FormatMediaTime(TimeSpan.FromSeconds(e.NewValue))} / {FormatMediaTime(session.Duration)}";
    }

    private void MediaVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_activeTab?.MediaSession is { HasAudio: true } session)
            session.Volume = e.NewValue;
    }

    private static string FormatMediaTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
            value = TimeSpan.Zero;

        int hours = (int)value.TotalHours;
        return hours > 0
            ? $"{hours:00}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _mediaUiTimer?.Stop();
        foreach (ViewerTab tab in _tabs)
            DisposeMediaSession(tab);
    }
}
