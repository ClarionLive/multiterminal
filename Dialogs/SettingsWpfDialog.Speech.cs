using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using MultiTerminal.Services.Speech;

namespace MultiTerminal.Dialogs
{
    /// <summary>Settings, Spoken replies (ticket 733eeaf4): the voice, its speed, a test, and the voice file's download.</summary>
    public partial class SettingsWpfDialog
    {
        private const string SpeechTestKey = "settings-test";
        private static readonly float[] SpeechSpeeds = { 0.8f, 0.9f, 1.0f, 1.1f, 1.2f, 1.3f, 1.5f };

        private readonly SpeechService _speech;
        private readonly SpeechModelStore _speechModel;
        private CancellationTokenSource _speechDownload;

        private (string Voice, float Speed) SelectedSpeech =>
            (SpeechVoices.All[Math.Max(0, SpeechVoiceCombo.SelectedIndex)].Id, SpeechSpeeds[Math.Max(0, SpeechSpeedCombo.SelectedIndex)]);

        private void LoadSpeech()
        {
            SpeechVoiceCombo.ItemsSource = SpeechVoices.All.Select(v => v.Label).ToList();
            SpeechVoiceCombo.SelectedIndex = SpeechVoices.All.ToList().FindIndex(v => v.Id == _settings.GetSpeechVoice());
            SpeechSpeedCombo.ItemsSource = SpeechSpeeds.Select(s => s == 1.0f ? "Normal" : s.ToString("0.0", CultureInfo.CurrentCulture) + "x").ToList();
            float speed = _settings.GetSpeechSpeed();
            SpeechSpeedCombo.SelectedIndex = Array.IndexOf(SpeechSpeeds, SpeechSpeeds.MinBy(s => Math.Abs(s - speed)));
            SpeechSayNameCheck.IsChecked = _settings.GetSpeechSayName();
            if (_speech != null) _speech.Failed += OnSpeechTestFailed;
            Closed += (s, e) =>
            {
                if (_speech != null) _speech.Failed -= OnSpeechTestFailed;
                _speechDownload?.Cancel();
                _speech?.Stop(SpeechTestKey);
            };
            ShowSpeechState();
        }

        private void OnSpeechTestFailed(string who, string problem)
        {
            if (who == SpeechTestKey) Dispatcher.BeginInvoke(() => SpeechStatusText.Text = problem);
        }

        private void SaveSpeech()
        {
            var (voice, speed) = SelectedSpeech;
            _settings.SetSpeechVoice(voice);
            _settings.SetSpeechSpeed(speed);
            _settings.SetSpeechSayName(SpeechSayNameCheck.IsChecked == true);
        }

        private void ShowSpeechState()
        {
            bool present = _speechModel?.IsPresent == true;
            bool downloading = _speechDownload != null;
            SpeechTestButton.IsEnabled = present && _speech != null;
            SpeechTestButton.Opacity = SpeechTestButton.IsEnabled ? 1.0 : 0.5;
            SpeechDownloadButton.Visibility = _speechModel == null || (present && !downloading) ? Visibility.Collapsed : Visibility.Visible;
            SpeechDownloadButton.Content = downloading ? "Cancel" : "Download voice";
            SpeechStatusText.Text = present
                ? "Turn it on with the speaker button on a terminal."
                : $"Needs a voice file ({SpeechModelStore.SizeText}, from GitHub). Replies are spoken on this PC and sent nowhere.";
        }

        private void SpeechTestButton_Click(object sender, RoutedEventArgs e) =>
            _speech?.Speak(SpeechTestKey, new[] { "Hi, this is how I will sound.", "The build is ready. Shall I start on the next ticket?" }, SelectedSpeech, interrupt: true);

        private async void SpeechDownloadButton_Click(object sender, RoutedEventArgs e)
        {
            if (_speechDownload != null)
            {
                _speechDownload.Cancel();
                return;
            }

            string problem = null;
            using var cancel = new CancellationTokenSource();
            _speechDownload = cancel;
            ShowSpeechState();
            try
            {
                var progress = new Progress<int>(p =>
                {
                    if (_speechDownload == cancel) SpeechStatusText.Text = $"Downloading the voice file: {p}%";
                });
                await _speechModel.DownloadAsync(progress, cancel.Token);
            }
            catch (OperationCanceledException)
            {
                problem = "Download cancelled.";
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }

            _speechDownload = null;
            ShowSpeechState();
            if (problem != null) SpeechStatusText.Text = problem;
        }
    }
}
