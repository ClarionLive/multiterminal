using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace MultiTerminal.Services.Speech
{
    public interface ISpeechPlayer
    {
        /// <summary>Plays the samples and returns when they end, or as soon as it is cancelled.</summary>
        Task PlayAsync(float[] samples, int sampleRate, CancellationToken cancellationToken);
    }

    /// <summary>Plays through Windows' default output device.</summary>
    public sealed class WaveOutSpeechPlayer : ISpeechPlayer
    {
        public async Task PlayAsync(float[] samples, int sampleRate, CancellationToken cancellationToken)
        {
            if (samples.Length == 0) return;
            cancellationToken.ThrowIfCancellationRequested();
            var pcm = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
                BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue));

            using var source = new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(sampleRate, 16, 1));
            using var output = new WaveOutEvent { DesiredLatency = 200 };
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (s, e) =>
            {
                if (e.Exception != null) ended.TrySetException(e.Exception);
                else ended.TrySetResult();
            };
            output.Init(source);
            output.Play();
            using (cancellationToken.Register(output.Stop))
                await ended.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
