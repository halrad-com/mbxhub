using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MBXDist.App;

/// <summary>Lists files from the source and shows their text. It never runs or changes them.</summary>
internal sealed class FileViewer : Form
{
    internal sealed record Entry(string Name, string FullPath)
    {
        public override string ToString() => Name;
    }

    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly ListBox _files = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true, AccessibleName = "Files in the source" };
    private readonly RichTextBox _text = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical,
        BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText, AccessibleName = "File contents"
    };
    private readonly CheckBox _format = new() { Text = "Format &Markdown", AutoSize = true, Checked = true, Visible = false };
    private readonly Font _mono = new("Consolas", 10);
    private string _source = "";
    private readonly Label _path = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(4, 8, 4, 8), AccessibleName = "File location" };
    private readonly Button _show = new() { Text = "&Show in folder", AutoSize = true, Enabled = false };
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
    private int _request;

    public FileViewer()
    {
        Text = "Other files";
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1000, 680);
        MinimumSize = new Size(560, 360);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        _split.Panel1.Controls.Add(_files);
        _split.Panel2.Controls.Add(_text);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(4) };
        bar.Controls.AddRange([_show, _format, _path]);
        _format.CheckedChanged += (_, _) => DisplayText();
        Disposed += (_, _) => _mono.Dispose();
        Controls.AddRange([_split, bar]);
        _files.SelectedIndexChanged += async (_, _) => await ShowSelectedAsync();
        _show.Click += (_, _) => ShowInFolder();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Load += (_, _) =>
        {
            InstallerDialog.CenterOver(this, Owner);
            _split.SplitterDistance = Math.Clamp(_split.Width * 3 / 10, _split.Panel1MinSize,
                _split.Width - _split.Panel2MinSize - _split.SplitterWidth);
        };
    }

    public void ShowFiles(IEnumerable<Entry> files, string selected)
    {
        _files.BeginUpdate();
        _files.Items.Clear();
        foreach (var file in files) _files.Items.Add(file);
        _files.EndUpdate();
        _files.SelectedItem = _files.Items.Cast<Entry>().FirstOrDefault(file => file.Name == selected);
        ActiveControl = _files;
    }

    private async Task ShowSelectedAsync()
    {
        int request = ++_request;
        _format.Visible = false;
        _source = "";
        _show.Enabled = _files.SelectedItem is Entry;
        if (_files.SelectedItem is not Entry file) { _text.Clear(); _path.Text = ""; return; }
        _path.Text = file.FullPath;
        _text.Text = "Reading…";
        string text;
        try { text = await Task.Run(() => Read(file.FullPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Trace.TraceWarning("Could not read {0}. {1}", file.FullPath, ex.Message);
            text = $"Could not read this file. {ex.Message}";
        }
        if (request != _request || IsDisposed) return; // Another file was selected meanwhile.
        _source = text;
        _format.Visible = text.Length <= 256 * 1024 && Path.GetExtension(file.FullPath).Equals(".md", StringComparison.OrdinalIgnoreCase);
        DisplayText();
    }

    // Format plain text only. Never interpret a package's contents as RTF or HTML.
    private void DisplayText()
    {
        _text.Clear();
        _text.Font = _mono;
        if (!_format.Visible || !_format.Checked)
        {
            _text.Text = _source;
            _text.Select(0, 0);
            return;
        }

        using var heading = new Font(Font.FontFamily, 14, FontStyle.Bold);
        using var bold = new Font(Font, FontStyle.Bold);
        var text = new StringBuilder();
        var styles = new List<(int Start, int Length, Font Font)>();
        void Add(string value, Font font)
        {
            styles.Add((text.Length, value.Length, font));
            text.Append(value);
        }

        bool code = false;
        using var reader = new StringReader(_source);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("```", StringComparison.Ordinal)) { code = !code; continue; }
            int level = line.Length - line.TrimStart('#').Length;
            if (code || line.StartsWith('|')) Add(line, _mono);
            else if (level is >= 1 and <= 6 && level < line.Length && line[level] == ' ')
                Add(line[(level + 1)..], level <= 2 ? heading : bold);
            else
            {
                if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                    line = "• " + line[2..];
                int start = 0;
                foreach (Match match in Regex.Matches(line, @"`[^`]+`|\*\*[^*]+\*\*"))
                {
                    text.Append(line, start, match.Index - start);
                    bool inlineCode = match.Value[0] == '`';
                    Add(inlineCode ? match.Value[1..^1] : match.Value[2..^2], inlineCode ? _mono : bold);
                    start = match.Index + match.Length;
                }
                text.Append(line.AsSpan(start));
            }
            text.Append('\n');
        }

        // Keep unusually dense documents from tying up the UI with thousands of selections.
        if (styles.Count > 2000)
        {
            _format.Visible = false;
            _text.Text = _source;
            _text.Select(0, 0);
            return;
        }

        _text.Font = Font;
        _text.Text = text.ToString();
        foreach (var span in styles)
        {
            _text.Select(span.Start, span.Length);
            _text.SelectionFont = span.Font;
        }
        _text.Select(0, 0);
        _text.ScrollToCaret();
    }

    private static string Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(file.Length, MaxBytes)];
        int count = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        bool utf16 = count > 1 && (bytes[0], bytes[1]) is (0xFF, 0xFE) or (0xFE, 0xFF);
        if (!utf16 && bytes.AsSpan(0, Math.Min(count, 8192)).Contains((byte)0))
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var lines = new List<string> { "This is not a text file, so its contents are not shown.", "" };
            if (!string.IsNullOrWhiteSpace(info.FileDescription)) lines.Add($"Description   {info.FileDescription}");
            if (!string.IsNullOrWhiteSpace(info.ProductVersion)) lines.Add($"Version       {info.ProductVersion}");
            lines.Add($"Size          {file.Length:N0} bytes");
            lines.Add($"Modified      {File.GetLastWriteTime(path):MMM d, yyyy h:mm tt}");
            return string.Join(Environment.NewLine, lines);
        }
        using var reader = new StreamReader(new MemoryStream(bytes, 0, count), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd().ReplaceLineEndings();
        return file.Length > MaxBytes ? text + Environment.NewLine + Environment.NewLine + "Only the first 8 MB is shown." : text;
    }

    private void ShowInFolder()
    {
        if (_files.SelectedItem is not Entry file) return;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var started = Process.Start(new ProcessStartInfo(explorer, $"/select,\"{file.FullPath}\"") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            Trace.TraceWarning("Could not open the folder of {0}. {1}", file.FullPath, ex.Message);
            _path.Text = $"Could not open the folder. {ex.Message}";
        }
    }
}
