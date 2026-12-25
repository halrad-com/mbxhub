using System.Drawing;
using System.Windows.Forms;

namespace MBXDist.App;

/// <summary>App-owned prompts follow the same Windows color mode and font as the installer.</summary>
internal sealed class InstallerDialog : Form
{
    internal static bool Confirm(Form owner, string heading, string message, string action,
        string cancel = "Cancel", Control? details = null)
        => ShowPrompt(owner, heading, message, details, cancel, [action, cancel]) == action;

    internal static void Inform(Form? owner, string heading, string message, Control? details = null)
        => ShowPrompt(owner, heading, message, details, "Close", ["Close"]);

    internal static string? Choose(Form owner, string heading, string message, string defaultChoice,
        params string[] choices) => ShowPrompt(owner, heading, message, null, defaultChoice, choices);

    private static string? ShowPrompt(Form? owner, string heading, string message, Control? details,
        string defaultChoice, string[] choices)
    {
        using var dialog = new InstallerDialog(owner, heading, message, details, defaultChoice, choices);
        // Closing the window never implies consent, even when Enter means "Check again".
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog._choice : null;
    }

    private string? _choice;

    private InstallerDialog(Form? owner, string heading, string message, Control? details,
        string defaultChoice, string[] choices)
    {
        Text = owner?.Text ?? "MBXHub installer";
        if (owner is not null) Icon = owner.Icon;
        AccessibleName = heading;
        StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
        ShowInTaskbar = owner is null;
        MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = owner?.Font ?? SystemFonts.MessageBoxFont;
        var headingFont = new Font(Font.FontFamily, Font.SizeInPoints + 4, FontStyle.Bold);
        Disposed += (_, _) => headingFont.Dispose();

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 8, 12, 8), TabIndex = 0
        };
        for (int i = choices.Length - 1; i >= 0; i--)
        {
            string choice = choices[i];
            var button = new Button
            {
                Text = choice, AutoSize = true, MinimumSize = new Size(96, 34),
                Padding = new Padding(8, 2, 8, 2), TabIndex = i
            };
            button.Click += (_, _) => { _choice = choice; DialogResult = DialogResult.OK; };
            actions.Controls.Add(button);
            if (choice == defaultChoice) AcceptButton = button;
        }

        var intro = new Panel { Dock = details is null ? DockStyle.Fill : DockStyle.Top, AutoScroll = true };
        var copy = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(16, 14, 16, 14),
            BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText
        };
        copy.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        copy.Controls.Add(new Label
        {
            AutoSize = true, UseMnemonic = false, Text = heading, Font = headingFont,
            ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText :
                Application.IsDarkModeEnabled ? Color.FromArgb(242, 171, 36) : Color.FromArgb(15, 29, 52)
        });
        if (message.Length > 0)
            copy.Controls.Add(new Label { AutoSize = true, Text = message, UseMnemonic = false, Margin = new Padding(3, 8, 3, 0) });
        intro.BackColor = copy.BackColor;
        intro.Controls.Add(copy);
        if (details is not null)
        {
            details.Dock = DockStyle.Fill;
            details.TabIndex = 1;
            Controls.Add(details);
        }
        Controls.Add(intro);
        Controls.Add(actions);

        Load += (_, _) =>
        {
            var work = Screen.FromControl(owner ?? this).WorkingArea;
            int limit = work.Height - (Height - ClientSize.Height) - LogicalToDeviceUnits(32);
            int width = Math.Min(LogicalToDeviceUnits(details is null ? 560 : 940), work.Width - LogicalToDeviceUnits(48));
            ClientSize = new Size(width, Math.Min(limit, LogicalToDeviceUnits(560)));
            int introHeight = copy.GetPreferredSize(new Size(width, 0)).Height;
            if (details is not null)
            {
                // Let long warnings use the available height while keeping several file rows visible.
                int room = Math.Max(limit / 3, limit - actions.Height - Font.Height * 9);
                intro.Height = Math.Min(introHeight, room);
            }
            int desired = actions.Height + (details is null ? introHeight : intro.Height + LogicalToDeviceUnits(380));
            ClientSize = new Size(width, Math.Min(limit, desired));
            MinimumSize = SizeFromClientSize(new Size(Math.Min(width, LogicalToDeviceUnits(440)),
                Math.Min(ClientSize.Height, actions.Height + (details is null ? Font.Height * 5 : intro.Height + Font.Height * 6))));
            if (AcceptButton is Button focus) ActiveControl = focus;
        };
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
        DialogResult = DialogResult.Cancel;
        return true;
    }
}
