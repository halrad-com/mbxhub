using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Text;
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
    private readonly TextBox _text = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = true,
        MaxLength = 0, Font = new Font("Consolas", 10), AccessibleName = "File contents"
    };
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
        bar.Controls.AddRange([_show, _path]);
        Controls.AddRange([_split, bar]);
        _files.SelectedIndexChanged += async (_, _) => await ShowSelectedAsync();
        _show.Click += (_, _) => ShowInFolder();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Load += (_, _) => _split.SplitterDistance = Math.Clamp(_split.Width * 3 / 10, _split.Panel1MinSize, _split.Width - _split.Panel2MinSize - _split.SplitterWidth);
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
        _text.Text = text;
        _text.Select(0, 0);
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
