using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using MultiTerminal.Docking;
using MultiTerminal.Services.Speech;

namespace MultiTerminal
{
    /// <summary>
    /// Spoken replies (ticket 733eeaf4): the speaker button on each pane, and the reply a finished turn hands MT
    /// (<c>POST /api/speech/reply</c>, from the plugin's Stop hook). Off on every pane until the Owner turns it on.
    /// </summary>
    public partial class MainForm
    {
        private readonly SpeechModelStore _speechModel = new SpeechModelStore();
        private SpeechService _speech;

        /// <summary>Called once, when the broker exists.</summary>
        private void StartSpokenReplies()
        {
            _speech = new SpeechService(
                new KokoroSpeechEngine(_speechModel),
                new WaveOutSpeechPlayer(),
                () => (_settings.GetSpeechVoice(), _settings.GetSpeechSpeed()));
            _speech.Failed += OnSpeechFailed;
            _mcpServer.Broker.SpokenReplyReceived = (docId, text) =>
            {
                var sentences = SpokenReplyText.Sentences(text); // here, on the request's thread, not the UI's
                if (sentences.Count > 0) PostUi(() => SpeakReply(docId, sentences));
            };
        }

        private void WireSpokenReplies(TerminalDocument doc)
        {
            doc.SpeakerClicked += (s, e) => ToggleSpeaker(doc);
            doc.FormClosed += (s, e) => _speech?.Stop(doc.DocId);
            if (doc.Terminal != null) doc.Terminal.KeyboardInput += (s, e) => _speech?.Stop(doc.DocId);
        }

        private void ToggleSpeaker(TerminalDocument doc)
        {
            if (doc.SpeaksReplies)
            {
                doc.SpeaksReplies = false;
                _speech?.Stop(doc.DocId);
                return;
            }

            if (!_speechModel.IsPresent)
            {
                MessageBox.Show(
                    this,
                    $"Spoken replies need a voice file ({SpeechModelStore.SizeText}), which is not on this PC yet.\n\nDownload it in Settings, Spoken replies. Then click the speaker again.",
                    "Spoken replies",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            doc.SpeaksReplies = true;
        }

        // A speaker that shows "on" and says nothing would look like an agent with nothing to say.
        private void OnSpeechFailed(string docId, string problem)
        {
            _debugLogService?.Warning("SpokenReplies", problem);
            PostUi(() => FindSpeakingPane(docId)?.TurnSpeakerOff(problem));
        }

        private TerminalDocument FindSpeakingPane(string docId) =>
            _gridManager?.GetTerminalDocuments().FirstOrDefault(d => d.SpeaksReplies && string.Equals(d.DocId, docId, StringComparison.Ordinal));

        private void SpeakReply(string docId, IReadOnlyList<string> sentences)
        {
            if (FindSpeakingPane(docId) != null) _speech?.Speak(docId, sentences);
        }
    }
}
