using System;
using FFmpeg.MediaPlayer;
using FFmpeg.Unsafe;
using NAudio.Wave;

namespace Viewer.Services;

internal sealed class MediaPlayerWaveProvider : IWaveProvider
{
    private readonly PlaybackEngine _engine;
    private readonly MediaPlaybackSession _session;

    public MediaPlayerWaveProvider(
        PlaybackEngine engine,
        MediaPlaybackSession session,
        WaveFormat waveFormat)
    {
        _engine = engine;
        _session = session;
        WaveFormat = waveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<byte> buffer)
    {
        _engine.WaitForAudio().GetAwaiter().GetResult();

        int samples = _engine.ReadAudio(buffer, out _);
        int bytesRead = samples * _engine.Channels * _engine.SampleFormat.GetBytesPerSample();
        bytesRead = Math.Clamp(bytesRead, 0, buffer.Length);

        if (bytesRead > 0)
            _session.CaptureVisualizerSamples(buffer[..bytesRead], WaveFormat);

        return bytesRead;
    }
}
