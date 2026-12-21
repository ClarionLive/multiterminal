using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Services.Speech
{
    /// <summary>A problem with the voice, worded for the Owner.</summary>
    public sealed class SpeechException : Exception
    {
        public SpeechException()
        {
        }

        public SpeechException(string message)
            : base(message)
        {
        }

        public SpeechException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    /// <summary>
    /// The Kokoro-82M voice file on this PC (Apache-2.0; hosted by KokoroSharpBinaries v2.0.0). It is downloaded only
    /// when the Owner agrees, and its size and SHA-256 are pinned: a file that does not match is never used.
    /// </summary>
    public sealed class SpeechModelStore
    {
        public const string FileName = "kokoro.onnx";
        public const string Url = "https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/download/v2.0.0/kokoro.onnx";
        public const string SizeText = "310 MB";

        private const long PinnedBytes = 325_508_342;
        private const string PinnedSha256 = "0cfd5e79aab70a3d8c1a57dc639835110ddb32c9f5ff4fdd1f4db202ea43bb05";

        private readonly long _bytes;
        private readonly string _sha256;
        private readonly HttpMessageHandler _handler;
        private int _downloading;

        public SpeechModelStore()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiTerminal", "speech"), PinnedBytes, PinnedSha256, null)
        {
        }

        internal SpeechModelStore(string folder, long bytes, string sha256, HttpMessageHandler handler)
        {
            FilePath = Path.Combine(folder, FileName);
            _bytes = bytes;
            _sha256 = sha256;
            _handler = handler;
        }

        public string FilePath { get; }

        /// <summary>The file is there at the right size. Cheap, and not proof: <see cref="OpenVerified"/> checks the content.</summary>
        public bool IsPresent
        {
            get
            {
                var file = new FileInfo(FilePath);
                return file.Exists && file.Length == _bytes;
            }
        }

        /// <summary>
        /// Opens the file and checks its content. Keep the stream open until the file has been loaded: it denies writing
        /// and deleting, so what was checked is what gets loaded. Slow; never call it on the UI thread.
        /// </summary>
        public FileStream OpenVerified()
        {
            FileStream stream = null;
            try
            {
                stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
                if (stream.Length == _bytes && Matches(SHA256.HashData(stream)))
                {
                    var result = stream;
                    stream = null;
                    return result;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SpeechException("The voice file could not be read: " + ex.Message, ex);
            }
            finally
            {
                stream?.Dispose();
            }

            throw new SpeechException("The voice file is damaged. Download it again in Settings, Spoken replies.");
        }

        /// <summary>Downloads the file. Call it only after the Owner has agreed. Nothing is left behind when it fails.</summary>
        public async Task DownloadAsync(IProgress<int> percent, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _downloading, 1) == 1)
                throw new SpeechException("The voice file is already being downloaded.");
            string part = FilePath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".part";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                using var http = _handler == null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
                http.Timeout = Timeout.InfiniteTimeSpan;
                using var response = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new SpeechException($"The download failed: the server answered {(int)response.StatusCode}.");

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long got = 0;
                using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    var buffer = new byte[1 << 16];
                    int last = -1;
                    int n;
                    while ((n = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        got += n;
                        if (got > _bytes) break;
                        sha.AppendData(buffer, 0, n);
                        await output.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                        int now = (int)(got * 100 / _bytes);
                        if (now != last)
                        {
                            last = now;
                            percent?.Report(now);
                        }
                    }
                }

                if (got != _bytes || !Matches(sha.GetHashAndReset()))
                    throw new SpeechException("The download is not the expected voice file, so it was not kept.");
                File.Move(part, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
            {
                throw new SpeechException("The download failed: " + ex.Message, ex);
            }
            finally
            {
                try
                {
                    File.Delete(part);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A leftover .part file is harmless.
                }

                Interlocked.Exchange(ref _downloading, 0);
            }
        }

        private bool Matches(byte[] hash) => string.Equals(Convert.ToHexString(hash), _sha256, StringComparison.OrdinalIgnoreCase);
    }
}
