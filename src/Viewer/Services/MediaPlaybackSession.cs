using System;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Windows.Threading;
using FFmpeg;
using FFmpeg.Audio;
using FFmpeg.MediaPlayer;
using FFmpeg.Skia;
using NAudio.Wave;
using SkiaSharp;

namespace Viewer.Services;

public sealed class MediaPlaybackSession : IDisposable
{
    private const int FftSize = 512;
    private const int VisualizerBarCount = 64;
    private const int AudioSampleRate = 48000;
    private static int _ffmpegInitialized;

    private readonly Dispatcher _dispatcher;
    private readonly object _frameLock = new();
    private readonly object _visualizerLock = new();
    private readonly Complex[] _fftBuffer = new Complex[FftSize];
    private readonly float[] _visualizerLevels = new float[VisualizerBarCount];

    private PlaybackEngine? _engine;
    private WasapiPlayer? _audioOutput;
    private NAudioMediaClock? _audioClock;
    private SKBitmap _frame = new();
    private bool _disposed;

    public MediaPlaybackSession()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public string SourcePath { get; private set; } = string.Empty;
    public bool HasAudio { get; private set; }
    public bool HasVideo { get; private set; }
    public bool CanSeek => _engine?.CanSeek ?? false;
    public bool IsPlaying => _engine?.State == PlayerState.Playing;
    public TimeSpan Position => _engine?.Clock.Position ?? TimeSpan.Zero;
    public TimeSpan Duration => _engine?.Duration ?? TimeSpan.Zero;

    public double Volume
    {
        get => _audioOutput?.Volume ?? 1.0;
        set
        {
            if (_audioOutput is not null)
                _audioOutput.Volume = (float)Math.Clamp(value, 0.0, 1.0);
        }
    }

    public event EventHandler? StateChanged;
    public event EventHandler? FrameAvailable;
    public event EventHandler<Exception>? Faulted;

    public static bool IsSupportedMediaFile(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is
            ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" or
            ".opus" or ".wma" or ".aiff" or ".aif" or ".ape" or ".ac3" or
            ".dts" or ".mka" or ".mp2" or ".amr" or ".caf" or ".mpc" or
            ".tta" or ".wv" or ".mid" or ".midi" or
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wmv" or
            ".flv" or ".m4v" or ".mpg" or ".mpeg" or ".m2v" or ".m2ts" or
            ".mts" or ".ts" or ".3gp" or ".ogv" or ".vob" or ".asf" or
            ".rm" or ".rmvb" or ".divx" or ".f4v" or ".mxf" or ".mpegts";
    }

    public void Open(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Interlocked.CompareExchange(ref _ffmpegInitialized, 1, 0) == 0)
        {
            try
            {
                string ffmpegDirectory = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "win-x64");
                FFmpegLoader.Initialize(ffmpegDirectory);
            }
            catch
            {
                Interlocked.Exchange(ref _ffmpegInitialized, 0);
                throw;
            }
        }

        SourcePath = Path.GetFullPath(path);
        _engine = PlaybackEngine.Open(SourcePath);
        HasAudio = _engine.AudioStream is not null;
        HasVideo = _engine.VideoStream is not null;

        if (!HasAudio && !HasVideo)
            throw new InvalidDataException("This file does not contain an audio or video stream.");

        if (HasAudio)
            ConfigureAudioOutput();

        _engine.MaxBufferDuration = TimeSpan.FromMinutes(1);
        _engine.PlayerStateChanged += Engine_PlayerStateChanged;
        _engine.Finished += Engine_Finished;
        _engine.Faulted += Engine_Faulted;
        _engine.Clock.ClockChanged += Engine_ClockChanged;

        if (HasVideo)
        {
            _engine.EnableVideoEvents(true);
            _engine.VideoFrameReady += Engine_VideoFrameReady;
        }
    }

    private void ConfigureAudioOutput()
    {
        PlaybackEngine engine = _engine!;

        // A fixed, widely supported shared-mode format keeps the audio output
        // independent of each file's source sample rate and channel layout.
        engine.SetAudioFilter(
            "aresample=48000,aformat=sample_fmts=flt:channel_layouts=stereo");

        _audioOutput = new WasapiPlayerBuilder()
            .WithSharedMode()
            .WithEventSync()
            .WithLatency(100)
            .Build();

        var outputFormat = WaveFormat.CreateIeeeFloatWaveFormat(AudioSampleRate, 2);
        _audioClock = new NAudioMediaClock(_audioOutput, engine, outputFormat);
        engine.Clock = _audioClock;

        var provider = new MediaPlayerWaveProvider(engine, this, outputFormat);
        _audioOutput.Init(provider);
    }

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _engine?.Play();
        RaiseStateChanged();
    }

    public void Pause()
    {
        if (_disposed)
            return;

        _engine?.Pause();
        RaiseStateChanged();
    }

    public void Stop()
    {
        if (_disposed)
            return;

        _engine?.Stop();
        RaiseStateChanged();
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || _engine is null || !_engine.CanSeek)
            return;

        TimeSpan target = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        if (Duration > TimeSpan.Zero && target > Duration)
            target = Duration;

        _engine.Seek(target);
        RaiseStateChanged();
    }

    public float[] GetVisualizerLevels()
    {
        lock (_visualizerLock)
            return (float[])_visualizerLevels.Clone();
    }

    internal void CaptureVisualizerSamples(ReadOnlySpan<byte> bytes, WaveFormat format)
    {
        int channels = Math.Max(1, format.Channels);
        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample != sizeof(float) || bytes.Length < FftSize * channels * bytesPerSample)
            return;

        lock (_visualizerLock)
        {
            for (int i = 0; i < FftSize; i++)
            {
                int offset = i * channels * bytesPerSample;
                float mono = 0;
                for (int channel = 0; channel < channels; channel++)
                    mono += BitConverter.ToSingle(bytes.Slice(offset + channel * bytesPerSample, sizeof(float)));
                mono /= channels;

                double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (FftSize - 1));
                _fftBuffer[i] = new Complex(mono * window, 0);
            }

            PerformFft(_fftBuffer);

            const int firstBin = 1;
            const int lastBin = FftSize / 2;
            for (int bar = 0; bar < VisualizerBarCount; bar++)
            {
                int start = firstBin + (int)Math.Round(
                    Math.Pow(lastBin / (double)firstBin, bar / (double)VisualizerBarCount));
                int end = firstBin + (int)Math.Round(
                    Math.Pow(lastBin / (double)firstBin, (bar + 1) / (double)VisualizerBarCount));
                end = Math.Clamp(end, start + 1, lastBin + 1);

                double peak = 0;
                for (int bin = start; bin < end; bin++)
                    peak = Math.Max(peak, _fftBuffer[bin].Magnitude * 2.0 / FftSize);

                float level = (float)Math.Clamp(Math.Sqrt(peak) * 1.45, 0, 1);
                _visualizerLevels[bar] = Math.Max(level, _visualizerLevels[bar] * 0.78f);
            }
        }
    }

    private static void PerformFft(Complex[] values)
    {
        int length = values.Length;
        for (int i = 1, j = 0; i < length; i++)
        {
            int bit = length >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;

            if (i < j)
                (values[i], values[j]) = (values[j], values[i]);
        }

        for (int size = 2; size <= length; size <<= 1)
        {
            double angle = -2.0 * Math.PI / size;
            Complex root = new(Math.Cos(angle), Math.Sin(angle));
            int half = size >> 1;

            for (int start = 0; start < length; start += size)
            {
                Complex factor = Complex.One;
                for (int i = 0; i < half; i++)
                {
                    Complex even = values[start + i];
                    Complex odd = factor * values[start + i + half];
                    values[start + i] = even + odd;
                    values[start + i + half] = even - odd;
                    factor *= root;
                }
            }
        }
    }

    public void DrawVideoFrame(SKCanvas canvas)
    {
        canvas.Clear(SKColors.Black);

        lock (_frameLock)
        {
            if (_frame.IsEmpty)
                return;

            SKRect bounds = canvas.LocalClipBounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                return;

            float scale = Math.Min(bounds.Width / _frame.Width, bounds.Height / _frame.Height);
            float width = _frame.Width * scale;
            float height = _frame.Height * scale;
            var destination = SKRect.Create(
                bounds.MidX - width / 2,
                bounds.MidY - height / 2,
                width,
                height);

            canvas.DrawBitmap(_frame, destination, new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
    }

    private void Engine_VideoFrameReady(object? sender, EventArgs e)
    {
        try
        {
            using var decodedFrame = _engine?.ReadVideo();
            if (decodedFrame is null)
                return;

            lock (_frameLock)
                decodedFrame.CopyTo(_frame);

            Dispatch(() => FrameAvailable?.Invoke(this, EventArgs.Empty));
        }
        catch (Exception exception)
        {
            Dispatch(() => Faulted?.Invoke(this, exception));
        }
    }

    private void Engine_PlayerStateChanged(object? sender, PlayerState e) => RaiseStateChanged();
    private void Engine_ClockChanged(object? sender, EventArgs e) => RaiseStateChanged();
    private void Engine_Finished(object? sender, EventArgs e) => RaiseStateChanged();
    private void Engine_Faulted(object? sender, Exception e) => Dispatch(() => Faulted?.Invoke(this, e));

    private void RaiseStateChanged() => Dispatch(() => StateChanged?.Invoke(this, EventArgs.Empty));

    private void Dispatch(Action action)
    {
        if (_dispatcher.CheckAccess())
            action();
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            _ = _dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var engine = _engine;
        _engine = null;

        if (engine is not null)
        {
            engine.PlayerStateChanged -= Engine_PlayerStateChanged;
            engine.Finished -= Engine_Finished;
            engine.Faulted -= Engine_Faulted;
            engine.Clock.ClockChanged -= Engine_ClockChanged;
            engine.VideoFrameReady -= Engine_VideoFrameReady;
        }

        _audioClock?.Dispose();
        _audioClock = null;
        _audioOutput = null;
        engine?.Dispose();

        lock (_frameLock)
        {
            _frame.Dispose();
            _frame = new SKBitmap();
        }
    }
}

internal sealed class NAudioMediaClock : IMediaClock, IDisposable
{
    private readonly WasapiPlayer _audioPlayer;
    private readonly PlaybackEngine _mediaPlayer;
    private readonly WaveFormat _waveFormat;
    private TimeSpan _positionOffset;

    public NAudioMediaClock(WasapiPlayer audioPlayer, PlaybackEngine mediaPlayer, WaveFormat waveFormat)
    {
        _audioPlayer = audioPlayer;
        _mediaPlayer = mediaPlayer;
        _waveFormat = waveFormat;
        _audioPlayer.PlaybackStopped += AudioPlayer_PlaybackStopped;
    }

    public TimeSpan Position => TimeSpan.FromSeconds(
        _audioPlayer.GetPosition() / (double)_waveFormat.AverageBytesPerSecond) + _positionOffset;
    public double Rate => 1.0;
    public bool IsRunning => _audioPlayer.PlaybackState == NAudio.Wave.PlaybackState.Playing;
    public event EventHandler? ClockChanged;

    private void AudioPlayer_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        _positionOffset = _mediaPlayer.Duration;
        ClockChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Seeked(TimeSpan position)
    {
        _audioPlayer.Stop();
        _positionOffset = position;
        ClockChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Start()
    {
        _audioPlayer.Play();
        ClockChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Pause()
    {
        _audioPlayer.Pause();
        ClockChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _audioPlayer.PlaybackStopped -= AudioPlayer_PlaybackStopped;
        _audioPlayer.Dispose();
    }
}
