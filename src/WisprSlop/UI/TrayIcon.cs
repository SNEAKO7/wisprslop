using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WisprSlop.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace WisprSlop.UI;

/// <summary>System-tray icon and menu: status, quick toggles, and quit.</summary>
public sealed class TrayIcon : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "WisprSlop";

    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _status;
    private readonly Drawing.Icon _glyph;
    private readonly Forms.ToolStripSeparator _filesSeparator = new();

    public TrayIcon(AppSettings settings, Func<string> lastText, Action onChanged, Action onQuit)
    {
        _glyph = DrawGlyph();
        _status = new Forms.ToolStripMenuItem("Starting…") { Enabled = false };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new Forms.ToolStripMenuItem(
            $"Hold {settings.HotkeyLabel()} · double-tap for hands-free · Esc cancels") { Enabled = false });
        menu.Items.Add(new Forms.ToolStripSeparator());

        menu.Items.Add("Copy last dictation", null, (_, _) =>
        {
            var t = lastText();
            if (t.Length > 0) System.Windows.Clipboard.SetText(t);
        });

        // Insert mode
        var insert = new Forms.ToolStripMenuItem("Insert text by");
        var paste = new Forms.ToolStripMenuItem("Pasting (fast, works in terminals)");
        var type = new Forms.ToolStripMenuItem("Typing characters (for apps that block paste)");
        void SyncInsert()
        {
            paste.Checked = settings.InsertMode == InsertMode.Paste;
            type.Checked = settings.InsertMode == InsertMode.Type;
        }
        paste.Click += (_, _) => { settings.InsertMode = InsertMode.Paste; SyncInsert(); onChanged(); };
        type.Click += (_, _) => { settings.InsertMode = InsertMode.Type; SyncInsert(); onChanged(); };
        insert.DropDownItems.AddRange([paste, type]);
        SyncInsert();
        menu.Items.Add(insert);

        // Language (needs a model reload, hence restart)
        var lang = new Forms.ToolStripMenuItem("Language");
        var en = new Forms.ToolStripMenuItem("English");
        var auto = new Forms.ToolStripMenuItem("Auto-detect (any language)");
        void SyncLang()
        {
            en.Checked = settings.Language == "en";
            auto.Checked = settings.Language == "auto";
        }
        en.Click += (_, _) => { settings.Language = "en"; SyncLang(); onChanged(); Restart(onQuit); };
        auto.Click += (_, _) => { settings.Language = "auto"; SyncLang(); onChanged(); Restart(onQuit); };
        lang.DropDownItems.AddRange([en, auto]);
        SyncLang();
        menu.Items.Add(lang);

        menu.Items.Add(Toggle("Remove filler words (um, uh)", () => settings.TidyText,
            v => { settings.TidyText = v; onChanged(); }));
        menu.Items.Add(Toggle("Show idle bar", () => settings.ShowIdleBar,
            v => { settings.ShowIdleBar = v; onChanged(); }));
        menu.Items.Add(Toggle("Start with Windows", IsAutoStart, SetAutoStart));

        menu.Items.Add(_filesSeparator);
        menu.Items.Add("Open settings file", null, (_, _) => OpenPath(System.IO.Path.Combine(AppSettings.Dir, "settings.json")));
        menu.Items.Add("Open log", null, (_, _) => OpenPath(System.IO.Path.Combine(AppSettings.Dir, "log.txt")));
        menu.Items.Add("Restart", null, (_, _) => Restart(onQuit));
        menu.Items.Add("Quit Wispr Slop", null, (_, _) => onQuit());

        _icon = new Forms.NotifyIcon
        {
            Icon = _glyph,
            Text = "Wispr Slop",
            ContextMenuStrip = menu,
            Visible = true
        };
    }

    /// <summary>Adds an item at the top of the menu, under the status lines.</summary>
    public void AddAtTop(Forms.ToolStripItem item)
    {
        var menu = _icon.ContextMenuStrip!;
        var firstSeparator = menu.Items.OfType<Forms.ToolStripSeparator>().First();
        menu.Items.Insert(menu.Items.IndexOf(firstSeparator) + 1, item);
    }

    /// <summary>Opens this menu at the mouse, as a right-click on the tray icon does.</summary>
    public void ShowMenu()
    {
        // NotifyIcon's own routine brings its window to the front first, so the menu closes when you click elsewhere.
        var show = typeof(Forms.NotifyIcon).GetMethod("ShowContextMenu",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (show is not null) show.Invoke(_icon, null);
        else _icon.ContextMenuStrip!.Show(Forms.Cursor.Position);
    }

    /// <summary>Adds a submenu (Talk back) after the dictation options.</summary>
    public void AddSubmenu(Forms.ToolStripMenuItem item)
    {
        var menu = _icon.ContextMenuStrip!;
        menu.Items.Insert(menu.Items.IndexOf(_filesSeparator), item);
    }

    public void SetStatus(string text)
    {
        _status.Text = text;
        // NotifyIcon tooltips are capped at 63 characters.
        _icon.Text = ("Wispr Slop — " + text) is var t && t.Length > 63 ? t[..63] : t;
    }

    private static Forms.ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new Forms.ToolStripMenuItem(text) { Checked = get(), CheckOnClick = true };
        item.CheckedChanged += (_, _) => set(item.Checked);
        return item;
    }

    private static bool IsAutoStart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunName) is string;
    }

    private static void SetAutoStart(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enable) key.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    private static void Restart(Action onQuit)
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        // The new instance waits on the single-instance mutex until this one has exited.
        Process.Start(new ProcessStartInfo(exe, "--restart") { UseShellExecute = false });
        onQuit();
    }

    private static void OpenPath(string path)
    {
        if (!System.IO.File.Exists(path)) return;
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Draws the tray glyph at runtime: five white bars on a dark rounded tile.</summary>
    private static Drawing.Icon DrawGlyph()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var tile = new Drawing.Drawing2D.GraphicsPath();
            tile.AddArc(1, 1, 12, 12, 180, 90);
            tile.AddArc(19, 1, 12, 12, 270, 90);
            tile.AddArc(19, 19, 12, 12, 0, 90);
            tile.AddArc(1, 19, 12, 12, 90, 90);
            tile.CloseFigure();
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 22, 22, 26));
            g.FillPath(bg, tile);

            int[] heights = [8, 14, 20, 14, 8];
            using var bar = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 242, 242, 245));
            for (var i = 0; i < heights.Length; i++)
            {
                var h = heights[i];
                g.FillRectangle(bar, 7 + i * 4, 16 - h / 2, 2.6f, h);
            }
        }

        var hIcon = bmp.GetHicon();
        using var temp = Drawing.Icon.FromHandle(hIcon);
        var icon = (Drawing.Icon)temp.Clone();
        DestroyIcon(hIcon);
        return icon;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _glyph.Dispose();
    }
}
