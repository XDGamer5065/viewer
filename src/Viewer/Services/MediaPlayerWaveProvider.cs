using System;
using System.Runtime.InteropServices;
using FFmpeg.MediaPlayer;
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
        int bytesPerSample = WaveFormat.BitsPerSample / 8;
        int bytesRead = samples * WaveFormat.Channels * bytesPerSample;
        bytesRead = Math.Clamp(bytesRead, 0, buffer.Length);

        if (bytesRead > 0)
        {
            // FFmpeg's audio filter emits packed 32-bit float stereo. Apply the
            // app's volume in software so opening a file never needs to query a
            // Windows audio-session COM object before WASAPI playback starts.
            if (WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat &&
                WaveFormat.BitsPerSample == sizeof(float) * 8)
            {
                float volume = (float)_session.Volume;
                if (volume < 1.0f)
                {
                    Span<float> floatSamples = MemoryMarshal.Cast<byte, float>(buffer[..bytesRead]);
                    for (int i = 0; i < floatSamples.Length; i++)
                        floatSamples[i] *= volume;
                }
            }

            _session.CaptureVisualizerSamples(buffer[..bytesRead], WaveFormat);
        }

        return bytesRead;
    }
}
