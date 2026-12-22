using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
using MultiTerminal.Services.Startup;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Errors on the UI thread (task c0cc6b59): recorded first, no dialog while MT closes, and a dialog that
    /// cannot open does not escape. The last behavioural test runs a real message loop; MT's own closing
    /// sequence and the real dialog need the running app.
    /// </summary>
    public sealed class UiThreadExceptionHandlerTests
    {
        private readonly List<string> _log = new();
        private int _quits;

        private UiThreadExceptionHandler Create(Func<Exception, DialogResult> dialog) => new(
            (source, ex) => _log.Add($"{source}: {ex.Message}"),
            ex => { _log.Add("dialog"); return dialog(ex); },
            () => _quits++);

        [Fact]
        public void The_error_is_recorded_before_the_dialog_opens()
        {
            Create(_ => DialogResult.Cancel).Handle(new InvalidOperationException("first"));

            Assert.Equal(new[] { "Application.ThreadException: first", "dialog" }, _log);
            Assert.Equal(0, _quits);
        }

        [Fact]
        public void Quit_in_the_dialog_still_quits()
        {
            Create(_ => DialogResult.Abort).Handle(new InvalidOperationException("first"));

            Assert.Equal(1, _quits);
        }

        [Fact]
        public void While_closing_the_error_is_recorded_and_no_dialog_opens()
        {
            var handler = Create(_ => DialogResult.Abort);
            handler.MarkShuttingDown();

            handler.Handle(new InvalidOperationException("teardown"));

            Assert.Equal(new[] { "Application.ThreadException (while closing): teardown" }, _log);
            Assert.Equal(0, _quits);
        }

        [Fact]
        public void A_dialog_that_cannot_open_is_recorded_and_the_next_error_still_gets_one()
        {
            bool fail = true;
            var handler = Create(_ => fail ? throw new InvalidOperationException("no owner") : DialogResult.Cancel);

            handler.Handle(new InvalidOperationException("first"));
            fail = false;
            handler.Handle(new InvalidOperationException("second"));

            Assert.Equal(
                new[]
                {
                    "Application.ThreadException: first",
                    "dialog",
                    "Application.ThreadException (the error window could not be shown): no owner",
                    "Application.ThreadException: second",
                    "dialog",
                },
                _log);
        }

        [Fact]
        public void An_error_while_the_dialog_is_open_is_recorded_without_a_second_dialog()
        {
            UiThreadExceptionHandler handler = null;
            handler = Create(_ =>
            {
                if (_log.Count < 10) handler.Handle(new InvalidOperationException("nested"));
                return DialogResult.Cancel;
            });

            handler.Handle(new InvalidOperationException("first"));

            Assert.Equal(
                new[] { "Application.ThreadException: first", "dialog", "Application.ThreadException: nested" }, _log);
        }

        [Fact]
        public void An_exception_from_a_window_message_reaches_the_handler_and_the_loop_goes_on()
        {
            Exception escaped = null;
            bool loopWentOn = false;
            var thread = new Thread(() =>
            {
                var handler = Create(_ => DialogResult.Cancel);
                handler.MarkShuttingDown();
                handler.Subscribe();
                try
                {
                    using var control = new Control();
                    _ = control.Handle;
                    control.BeginInvoke(new Action(() => throw new InvalidOperationException("from the loop")));
                    control.BeginInvoke(new Action(() => { loopWentOn = true; Application.ExitThread(); }));
                    Application.Run();
                }
                catch (Exception ex)
                {
                    escaped = ex;
                }
                finally
                {
                    handler.Unsubscribe();
                }
            })
            { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "The message loop did not end.");
            Assert.Null(escaped);
            Assert.True(loopWentOn);
            Assert.Equal(new[] { "Application.ThreadException (while closing): from the loop" }, _log);
        }
    }
}
