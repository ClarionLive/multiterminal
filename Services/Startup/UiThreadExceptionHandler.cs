#nullable enable

using System;
using System.Threading;
using System.Windows.Forms;

namespace MultiTerminal.Services.Startup
{
    /// <summary>
    /// Handles exceptions that escape a UI-thread event handler (<see cref="Application.ThreadException"/>).
    /// </summary>
    /// <remarks>
    /// <para><b>Why it exists (task c0cc6b59):</b> without a subscriber WinForms shows its own error dialog
    /// and records nothing. While MT was closing, a control being torn down threw, the dialog then failed to
    /// open because the main window was already going away, and THAT second exception ended the process. The
    /// crash report held only the dialog's failure, never the first exception.</para>
    /// <para>Now the first exception is always written to the crash log before anything else. While MT is
    /// shutting down nothing is shown: layout, session and settings are already saved, and the shutdown
    /// failsafe ends the process. At any other time the same WinForms dialog appears as before (Quit still
    /// quits), but one that cannot open is recorded instead of ending MT.</para>
    /// </remarks>
    internal sealed class UiThreadExceptionHandler
    {
        private const string Source = "Application.ThreadException";
        private static UiThreadExceptionHandler? _installed;

        private readonly Action<string, Exception> _record;
        private readonly Func<Exception, DialogResult> _showDialog;
        private readonly Action _quit;
        private volatile bool _shuttingDown;
        private bool _dialogOpen; // UI thread only

        internal UiThreadExceptionHandler(
            Action<string, Exception> record, Func<Exception, DialogResult> showDialog, Action quit)
        {
            _record = record;
            _showDialog = showDialog;
            _quit = quit;
        }

        /// <summary>
        /// Subscribes the handler. Call on the UI thread, before any window exists:
        /// <see cref="Application.ThreadException"/> belongs to the thread that subscribes.
        /// </summary>
        public static void Install()
        {
            if (_installed != null) return;
            _installed = new UiThreadExceptionHandler(
                (source, ex) => UnhandledExceptionLogger.Record(source, ex, isTerminating: false),
                ShowWinFormsDialog,
                Quit);
            _installed.Subscribe();
        }

        /// <summary>
        /// From here on errors are only recorded. Call once everything worth saving is saved and the
        /// shutdown failsafe is running, so an error earlier in closing is still shown.
        /// </summary>
        public static void BeginShutdown() => _installed?.MarkShuttingDown();

        internal void Subscribe() => Application.ThreadException += OnThreadException;

        internal void Unsubscribe() => Application.ThreadException -= OnThreadException;

        internal void MarkShuttingDown() => _shuttingDown = true;

        /// <summary>Never throws: an exception from here would end the process, which is the bug this fixes.</summary>
        internal void Handle(Exception exception)
        {
            _record(_shuttingDown ? Source + " (while closing)" : Source, exception);

            // One dialog at a time: its own message loop can deliver the next exception. That one is recorded.
            if (_shuttingDown || _dialogOpen) return;

            DialogResult answer;
            _dialogOpen = true;
            try
            {
                answer = _showDialog(exception);
            }
#pragma warning disable CA1031 // any failure to show the dialog is recorded; rethrowing would end MT
            catch (Exception dialogFailure)
#pragma warning restore CA1031
            {
                _record(Source + " (the error window could not be shown)", dialogFailure);
                return;
            }
            finally
            {
                _dialogOpen = false;
            }

            if (answer == DialogResult.Abort) _quit();
        }

        private void OnThreadException(object sender, ThreadExceptionEventArgs e) => Handle(e.Exception);

        private static DialogResult ShowWinFormsDialog(Exception exception)
        {
            using var dialog = new ThreadExceptionDialog(exception);
            return dialog.ShowDialog();
        }

        // What WinForms itself does for the dialog's Quit button.
        private static void Quit()
        {
            Application.Exit();
            Environment.Exit(0);
        }
    }
}
