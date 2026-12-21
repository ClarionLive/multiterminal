using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MultiTerminal.Services.Speech
{
    /// <summary>Makes speech from text. Calls are blocking and come one at a time from <see cref="SpeechService"/>.</summary>
    public interface ISpeechEngine : IDisposable
    {
        int SampleRate { get; }

        float[] Synthesize(string sentence, string voice, float speed, CancellationToken cancellationToken);

        /// <summary>Frees the loaded voice (about 800 MB). It loads again at the next sentence.</summary>
        void Unload();
    }

    /// <summary>
    /// Kokoro-82M on this PC's CPU, with KokoroSharp's English phonemiser and voices. MT builds the ONNX session itself
    /// from the checked file; KokoroSharp's own loader, downloader and playback are never used.
    /// </summary>
    public sealed class KokoroSpeechEngine : ISpeechEngine
    {
        // Measured on a 16-thread PC (ticket 733eeaf4): 4 threads beat 2, and 8 were no faster.
        private static readonly int Threads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

        private readonly SpeechModelStore _store;
        private readonly object _lock = new();
        private InferenceSession _session;

        public KokoroSpeechEngine(SpeechModelStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        public int SampleRate => 24_000;

        public float[] Synthesize(string sentence, string voice, float speed, CancellationToken cancellationToken)
        {
            voice = SpeechVoices.Normalize(voice);
            lock (_lock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string voiceFile = Path.Combine(AppContext.BaseDirectory, "voices", voice + ".npy");
                if (!File.Exists(voiceFile)) throw new SpeechException("The voices folder is missing beside MultiTerminal.exe.");
                var style = KokoroVoice.FromPath(voiceFile).Features;
                int[] tokens = Tokenizer.Tokenize(sentence, SpeechVoices.IsBritish(voice) ? "en-gb" : "en-us", preprocess: true);
                var session = Load(cancellationToken);
                var audio = new List<float>();
                foreach (int[] segment in SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig { MaxFirstSegmentLength = KokoroModel.maxTokens }))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    audio.AddRange(Infer(session, segment, style, speed, cancellationToken));
                }

                return audio.ToArray();
            }
        }

        public void Unload()
        {
            lock (_lock)
            {
                _session?.Dispose();
                _session = null;
            }
        }

        public void Dispose() => Unload();

        private InferenceSession Load(CancellationToken cancellationToken)
        {
            if (_session != null) return _session;
            using var verified = _store.OpenVerified();
            cancellationToken.ThrowIfCancellationRequested();
            using var options = new SessionOptions { IntraOpNumThreads = Threads, InterOpNumThreads = 1 };
            return _session = new InferenceSession(_store.FilePath, options);
        }

        /// <summary>
        /// One Kokoro call. Adapted from KokoroSharp 0.8.5's KokoroModel.Infer (Copyright (c) Lyrcaxis, MIT licence,
        /// https://github.com/Lyrcaxis/KokoroSharp), so that a cancel can stop it.
        /// </summary>
        private static float[] Infer(InferenceSession session, int[] tokens, float[,,] voice, float speed, CancellationToken cancellationToken)
        {
            int n = Math.Min(tokens.Length, KokoroModel.maxTokens);
            if (n == 0) return Array.Empty<float>();
            var ids = new DenseTensor<long>(new[] { 1, n + 2 });
            for (int i = 0; i < n; i++) ids[0, i + 1] = tokens[i] >= 0 ? tokens[i] : 4;
            int width = voice.GetLength(2);
            var style = new DenseTensor<float>(new[] { 1, width });
            for (int i = 0; i < width; i++) style[0, i] = voice[n - 1, 0, i];
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("tokens", ids),
                NamedOnnxValue.CreateFromTensor("style", style),
                NamedOnnxValue.CreateFromTensor("speed", new DenseTensor<float>(new[] { speed }, new[] { 1 })),
            };
            using var run = new RunOptions();
            using var stop = cancellationToken.Register(() => run.Terminate = true);
            try
            {
                using var results = session.Run(inputs, session.OutputMetadata.Keys.ToList(), run);
                return results[0].AsTensor<float>().ToArray();
            }
            catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
    }
}
