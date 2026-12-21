using System;
using System.Drawing;
using System.Windows.Forms;
using MultiTerminal.Services;

namespace MultiTerminal.Dialogs
{
    /// <summary>
    /// Asks the Owner before MT forks a GitHub repository (task 5268da3a). It opens without taking the
    /// keyboard, so typing in a terminal cannot answer it; "Don't" is the default for Enter, Space and Esc;
    /// "Make the fork" cannot be pressed for the first moment; no answer counts as no.
    /// </summary>
    public sealed class ForkConfirmDialog : Form
    {
        /// <summary>How long the window waits before it closes as a no.</summary>
        public static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(3);

        private const int ArmDelayMs = 1200;

        // In the Controls collection; disposed by Form.Dispose.
#pragma warning disable CA2213
        private readonly Button _make;
        private readonly Button _dont;
#pragma warning restore CA2213
        private readonly Font _bold;
        private readonly Timer _arm = new Timer { Interval = ArmDelayMs };
        private readonly Timer _expire = new Timer { Interval = (int)AnswerTime.TotalMilliseconds };

        public ForkConfirmDialog(GitHubForkQuestion question)
        {
            if (question == null) throw new ArgumentNullException(nameof(question));

            Text = "Make a fork on GitHub?";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(16);
            _bold = new Font(Font, FontStyle.Bold);

            var rows = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Location = new Point(16, 16),
            };
            rows.Controls.Add(Line($"Fork {question.Repository} into {question.Login}?", _bold));
            rows.Controls.Add(Line(DescribeVisibility(question.IsPublic), Font));
            rows.Controls.Add(Line($"{question.AskedBy} is asking. MultiTerminal will use your saved {question.Login} login.", Font));

            var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 8, 0, 0) };
            _dont = new Button { Text = "Don't", AutoSize = true, Padding = new Padding(10, 3, 10, 3) };
            _make = new Button { Text = "Make the fork", AutoSize = true, Padding = new Padding(10, 3, 10, 3), Enabled = false };
            _dont.Click += (_, _) => Close();
            _make.Click += (_, _) =>
            {
                Approved = true;
                Close();
            };
            buttons.Controls.Add(_dont);
            buttons.Controls.Add(_make);
            rows.Controls.Add(buttons);
            Controls.Add(rows);

            AcceptButton = _dont;
            CancelButton = _dont;
            ActiveControl = _dont;

            _arm.Tick += (_, _) =>
            {
                _arm.Stop();
                _make.Enabled = true;
            };
            _expire.Tick += (_, _) => Close();
        }

        /// <summary>True only once "Make the fork" was pressed.</summary>
        public bool Approved { get; private set; }

        /// <inheritdoc />
        protected override bool ShowWithoutActivation => true;

        /// <summary>What the window says about who will be able to see the fork.</summary>
        internal static string DescribeVisibility(bool isPublic) =>
            isPublic ? "The fork will be public: anyone can see it." : "The original is private. GitHub keeps the fork private too.";

        /// <inheritdoc />
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _arm.Start();
            _expire.Start();
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _arm.Dispose();
                _expire.Dispose();
            }

            base.Dispose(disposing);
            if (disposing) _bold.Dispose();
        }

        private static Label Line(string text, Font font) => new Label
        {
            UseMnemonic = false,
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            Margin = new Padding(0, 0, 0, 8),
            Font = font,
        };
    }
}
