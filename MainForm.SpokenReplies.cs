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

        // The pane whose reply is being heard, for the top bar's label and stop button (ticket ed6ad40e).
        private string _speakingDocId;

        /// <summary>Called once, when the broker exists.</summary>
        private void StartSpokenReplies()
        {
            _speech = new SpeechService(
                new KokoroSpeechEngine(_speechModel),
                new WaveOutSpeechPlayer(),
                () => (_settings.GetSpeechVoice(), _settings.GetSpeechSpeed()));
            _speech.Failed += OnSpeechFailed;
            _speech.Started += docId => PostUi(() => ShowSpeaking(docId, true));
            _speech.Ended += docId => PostUi(() => ShowSpeaking(docId, false));
            _mcpServer.Broker.SpokenReplyReceived = (docId, text) =>
            {
                var sentences = SpokenReplyText.Sentences(text); // here, on the request's thread, not the UI's
                if (sentences.Count > 0) PostUi(() => SpeakReply(docId, sentences));
            };
        }

        private void WireSpokenReplies(TerminalDocument doc)
        {
            doc.SpeakerClicked += (s, e) => ToggleSpeaker(doc);
            doc.SpeakerMenuRequested += (s, at) => ShowVoiceMenu(doc, at);

            // The agent's name arrives after the pane is made and can change, so the voice is looked up when shown.
            doc.SpeakerHovered += (s, e) => ShowPaneVoice(doc);
            ShowPaneVoice(doc);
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
            ShowPaneVoice(doc);
        }

        // ── A voice per agent (ticket 9c87624e) ───────────────────────────────────

        private void ShowPaneVoice(TerminalDocument doc)
        {
            string voice = _settings.GetSpeechVoiceFor(doc.OriginalAgentName);
            doc.SpeakerVoiceName = SpeechVoices.All.FirstOrDefault(v => v.Id == voice)?.Label;
        }

        private void ShowVoiceMenu(TerminalDocument doc, System.Drawing.Point at)
        {
            string agent = doc.OriginalAgentName;
#pragma warning disable CA2000 // disposed when it closes (below)
            var menu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
#pragma warning restore CA2000
            menu.Closed += (s, e) =>
            {
                doc.FocusTerminal(); // keys typed next belong in the terminal, not on the button
                BeginInvoke(new Action(menu.Dispose));
            };
            if (string.IsNullOrWhiteSpace(agent))
            {
                menu.Items.Add(new ToolStripMenuItem("This terminal has no agent name yet, so it uses the voice in Settings.") { Enabled = false });
                menu.Show(doc.SpeakerButton, at);
                return;
            }

            string own = _settings.GetOwnSpeechVoice(agent);
            string fallback = SpeechVoices.All.First(v => v.Id == _settings.GetSpeechVoice()).Label;
            menu.Items.Add(new ToolStripMenuItem("Voice for " + agent) { Enabled = false });
            var useDefault = new ToolStripMenuItem($"Same as Settings ({fallback})") { Checked = own == null };
            useDefault.Click += (s, e) => ChooseVoice(doc, agent, null);
            menu.Items.Add(useDefault);
            menu.Items.Add(new ToolStripSeparator());
            foreach (var voice in SpeechVoices.All)
            {
                var item = new ToolStripMenuItem(voice.Label) { Checked = voice.Id == own };
                item.Click += (s, e) => ChooseVoice(doc, agent, voice.Id);
                menu.Items.Add(item);
            }

            menu.Show(doc.SpeakerButton, at);
        }

        private void ChooseVoice(TerminalDocument chosenIn, string agent, string voice)
        {
            _settings.SetSpeechVoiceFor(agent, voice);
            foreach (var doc in _gridManager.GetAllTerminalDocuments().Where(d => string.Equals(d.OriginalAgentName, agent, StringComparison.OrdinalIgnoreCase)))
                ShowPaneVoice(doc);

            if (!_speechModel.IsPresent) return; // the voice file comes from Settings; the choice is kept meanwhile
            _speech?.Speak(chosenIn.DocId, new[] { $"Hi, I'm {agent}. This is my voice." }, (_settings.GetSpeechVoiceFor(agent), _settings.GetSpeechSpeed()), interrupt: true);
        }

        // A speaker that shows "on" and says nothing would look like an agent with nothing to say.
        private void OnSpeechFailed(string docId, string problem)
        {
            _debugLogService?.Warning("SpokenReplies", problem);
            PostUi(() => _gridManager?.GetAllTerminalDocuments().FirstOrDefault(d => string.Equals(d.DocId, docId, StringComparison.Ordinal))?.TurnSpeakerOff(problem));
        }

        /// <summary>The top bar's "is speaking" label: go to that terminal.</summary>
        private void ShowSpeakingPane()
        {
            if (FindPane(_speakingDocId) is { } pane) BringPaneToFront(pane);
        }

        private TerminalDocument FindPane(string docId) =>
            docId == null ? null : _gridManager?.GetAllTerminalDocuments().FirstOrDefault(d => string.Equals(d.DocId, docId, StringComparison.Ordinal));

        /// <summary>The top bar says who is speaking, and that pane's speaker pulses, while its reply is heard.</summary>
        private void ShowSpeaking(string docId, bool speaking)
        {
            var pane = FindPane(docId);
            pane?.SetSpeaking(speaking);
            if (speaking)
            {
                if (pane == null) return; // Settings' Test button
                _speakingDocId = docId;
                string name = string.IsNullOrWhiteSpace(pane.OriginalAgentName) ? pane.Text : pane.OriginalAgentName;
                _dashboardHeader?.UpdateSpeaking(name);
                _attentionPanel?.SetSpeakingAgent(pane.OriginalAgentName);
            }
            else if (docId == _speakingDocId)
            {
                _speakingDocId = null;
                _dashboardHeader?.UpdateSpeaking(null);
                _attentionPanel?.SetSpeakingAgent(null);
            }
        }

        private TerminalDocument FindSpeakingPane(string docId) =>
            _gridManager?.GetAllTerminalDocuments().FirstOrDefault(d => d.SpeaksReplies && string.Equals(d.DocId, docId, StringComparison.Ordinal));

        private void SpeakReply(string docId, IReadOnlyList<string> sentences)
        {
            var doc = FindSpeakingPane(docId);
            if (doc == null) return;
            if (_settings.GetSpeechSayName()) sentences = SpokenReplyText.WithName(sentences, doc.OriginalAgentName);
            _speech?.Speak(docId, sentences, (_settings.GetSpeechVoiceFor(doc.OriginalAgentName), _settings.GetSpeechSpeed()));
        }
    }
}
