using System.Collections.Generic;
using System.Linq;

namespace MultiTerminal.Services.Speech
{
    /// <summary>One Kokoro voice: its file name without extension, and how Settings names it.</summary>
    public sealed record SpeechVoice(string Id, string Label);

    /// <summary>The English Kokoro voices MT ships (voices\*.npy beside MultiTerminal.exe).</summary>
    public static class SpeechVoices
    {
        public const string Default = "af_heart";

        public static IReadOnlyList<SpeechVoice> All { get; } = new[]
        {
            "af_heart", "af_alloy", "af_aoede", "af_bella", "af_jessica", "af_kore", "af_nicole", "af_nova", "af_river", "af_sarah", "af_sky",
            "am_adam", "am_echo", "am_eric", "am_fenrir", "am_liam", "am_michael", "am_onyx", "am_puck", "am_santa",
            "bf_alice", "bf_emma", "bf_isabella", "bf_lily",
            "bm_daniel", "bm_fable", "bm_george", "bm_lewis",
        }.Select(id => new SpeechVoice(id, Describe(id))).ToList();

        public static bool IsShipped(string id) => All.Any(v => v.Id == id);

        public static string Normalize(string id) => IsShipped(id) ? id : Default;

        public static bool IsBritish(string id) => id.StartsWith('b');

        private static string Describe(string id) =>
            char.ToUpperInvariant(id[3]) + id.Substring(4) + (IsBritish(id) ? " (British, " : " (American, ") + (id[1] == 'f' ? "female)" : "male)");
    }
}
