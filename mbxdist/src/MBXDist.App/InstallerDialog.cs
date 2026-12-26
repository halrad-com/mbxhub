using System.Drawing;
using System.Windows.Forms;

namespace MBXDist.App;

/// <summary>App-owned prompts follow the same Windows color mode and font as the installer.</summary>
internal sealed class InstallerDialog : Form
{
    internal static bool Confirm(Form owner, string heading, string message, string action,
        string cancel = "Cancel", Control? details = null, (string Label, string Value)[]? fields = null,
        string? warning = null)
        => ShowPrompt(owner, heading, message, details, cancel, [action, cancel], fields, warning) == action;

    internal static void Inform(Form? owner, string heading, string message, Control? details = null,
        (string Label, string Value)[]? fields = null, string? warning = null)
        => ShowPrompt(owner, heading, message, details, "Close", ["Close"], fields, warning);

    internal static string? Choose(Form owner, string heading, string message, string defaultChoice,
        string[] choices, (string Label, string Value)[]? fields = null, string[]? locations = null)
        => ShowPrompt(owner, heading, message, null, defaultChoice, choices, fields, null, locations);

    private static string? ShowPrompt(Form? owner, string heading, string message, Control? details,
        string defaultChoice, string[] choices, (string Label, string Value)[]? fields, string? warning, string[]? locations = null)
    {
        using var dialog = new InstallerDialog(owner, heading, message, details, defaultChoice, choices, fields, warning, locations);
        // Closing the window never implies consent, even when Enter means "Check again".
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog._choice : null;
    }

    // Center after layout and DPI scaling, including for owned modeless windows.
    internal static void CenterOver(Form window, Form? owner)
    {
        var work = Screen.FromControl(owner ?? window).WorkingArea;
        var parent = owner?.Bounds ?? work;
        var size = new Size(Math.Min(window.Width, work.Width), Math.Min(window.Height, work.Height));
        if (window.MinimumSize.Width > size.Width || window.MinimumSize.Height > size.Height)
            window.MinimumSize = new Size(Math.Min(window.MinimumSize.Width, size.Width), Math.Min(window.MinimumSize.Height, size.Height));
        int x = Math.Clamp(parent.Left + (parent.Width - size.Width) / 2, work.Left, work.Right - size.Width);
        int y = Math.Clamp(parent.Top + (parent.Height - size.Height) / 2, work.Top, work.Bottom - size.Height);
        window.SetBounds(x, y, size.Width, size.Height);
    }

    private string? _choice;

    private InstallerDialog(Form? owner, string heading, string message, Control? details,
        string defaultChoice, string[] choices, (string Label, string Value)[]? fields, string? warning, string[]? locations)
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
        var bold = new Font(Font, FontStyle.Bold);
        Disposed += (_, _) => { headingFont.Dispose(); bold.Dispose(); };

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), TabIndex = 0
        };
        actions.Paint += (_, e) => e.Graphics.DrawLine(SystemPens.ControlDark, 0, 0, actions.Width, 0);
        for (int i = choices.Length - 1; i >= 0; i--)
        {
            string choice = choices[i];
            var button = new Button
            {
                Text = choice, UseMnemonic = false, AutoSize = true, MinimumSize = new Size(96, 36),
                Padding = new Padding(8, 2, 8, 2), TabIndex = i
            };
            button.Click += (_, _) => { _choice = choice; DialogResult = DialogResult.OK; };
            actions.Controls.Add(button);
            if (choice == defaultChoice) AcceptButton = button;
        }

        var intro = new Panel { Dock = details is null ? DockStyle.Fill : DockStyle.Top, AutoScroll = true };
        var copy = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Padding = new Padding(18, 16, 18, 16),
            BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText
        };
        var keyColumn = new ColumnStyle(SizeType.AutoSize);
        var valueColumn = new ColumnStyle(SizeType.Percent, 100);
        copy.ColumnStyles.Add(locations is null ? keyColumn : valueColumn);
        copy.ColumnStyles.Add(locations is null ? valueColumn : keyColumn);

        Label Paragraph(string text, Font font, Padding margin)
        {
            var label = new Label
            {
                Text = text, Font = font, AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false, Margin = margin
            };
            copy.Controls.Add(label, 0, copy.RowCount++);
            copy.SetColumnSpan(label, 2);
            return label;
        }

        bool contrast = SystemInformation.HighContrast, dark = Application.IsDarkModeEnabled;
        var title = Paragraph(heading, headingFont, new Padding(3, 0, 3, 9));
        title.ForeColor = contrast ? SystemColors.WindowText : dark ? Color.FromArgb(242, 171, 36) : Color.FromArgb(15, 29, 52);
        foreach (var (key, value) in fields ?? [])
        {
            int row = copy.RowCount++;
            copy.Controls.Add(new Label
            {
                Text = key, Font = bold, AutoSize = true, UseMnemonic = false, Margin = new Padding(3, 4, 20, 4)
            }, 0, row);
            copy.Controls.Add(new Label
            {
                Text = value, AccessibleName = $"{key}    {value}", UseMnemonic = false, AutoSize = true,
                Dock = DockStyle.Top, Margin = new Padding(0, 4, 3, 4)
            }, 1, row);
        }
        if (message.Length > 0)
            Paragraph(message, Font, new Padding(3, fields?.Length > 0 ? 10 : 0, 3, 2));
        foreach (string path in locations ?? [])
        {
            int row = copy.RowCount++;
            copy.Controls.Add(new Label
            {
                Text = path, UseMnemonic = false, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(3, 5, 15, 5)
            }, 0, row);
            var use = new Button
            {
                Text = "Use this copy", AccessibleName = $"Use MusicBee at {path}",
                AutoSize = true, Padding = new Padding(6, 2, 6, 2), Margin = new Padding(3, 5, 3, 5)
            };
            use.Click += (_, _) => { _choice = path; DialogResult = DialogResult.OK; };
            copy.Controls.Add(use, 1, row);
        }
        if (!string.IsNullOrWhiteSpace(warning))
        {
            var caption = Paragraph("Warning", bold, new Padding(3, 12, 3, 0));
            var body = Paragraph(warning, Font, new Padding(3, 0, 3, 2));
            caption.Padding = new Padding(10, 8, 10, 2);
            body.Padding = new Padding(10, 0, 10, 9);
            if (!contrast)
            {
                caption.ForeColor = dark ? Color.FromArgb(255, 205, 107) : Color.FromArgb(121, 64, 0);
                caption.BackColor = body.BackColor = dark ? Color.FromArgb(61, 48, 29) : Color.FromArgb(255, 244, 218);
            }
        }

        intro.BackColor = copy.BackColor;
        intro.Controls.Add(copy);
        if (details is not null)
        {
            details.Dock = DockStyle.Fill;
            details.TabIndex = 1;
            if (details is DataGridView grid) grid.ColumnHeadersDefaultCellStyle.Font = bold;
            Controls.Add(details);
        }
        Controls.Add(intro);
        Controls.Add(actions);

        Load += (_, _) =>
        {
            var work = Screen.FromControl(owner ?? this).WorkingArea;
            int limit = Math.Max(1, work.Height - (Height - ClientSize.Height) - LogicalToDeviceUnits(32));
            int rowWidth = actions.Padding.Horizontal + actions.Controls.Cast<Button>().Sum(b => b.PreferredSize.Width + b.Margin.Horizontal);
            int width = Math.Min(Math.Max(LogicalToDeviceUnits(details is null ? 560 : 940), rowWidth),
                Math.Max(1, work.Width - LogicalToDeviceUnits(48)));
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
            CenterOver(this, owner);
        };
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
        DialogResult = DialogResult.Cancel;
        return true;
    }
}
