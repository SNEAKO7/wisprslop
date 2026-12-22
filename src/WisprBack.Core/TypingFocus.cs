namespace WisprBack.Core;

/// <summary>A text box on screen, as far as it matters for finding it again.</summary>
public readonly record struct BoxInfo(string Class, string Name, double X, double Y, double Width, double Height);

/// <summary>Where dictated text can go: which focus takes typing, and which box of a window is the one you were in.</summary>
public static class TypingFocus
{
    // Focus on one of these clearly isn't a place to type.
    private static readonly HashSet<string> NotForTyping = new(StringComparer.Ordinal)
    {
        "Button", "List", "ListItem", "Tree", "TreeItem", "Menu", "MenuItem", "MenuBar", "TabItem", "Hyperlink",
        "Image", "CheckBox", "RadioButton", "ToolBar", "TitleBar", "ScrollBar", "SplitButton", "DataItem", "Header",
        "HeaderItem",
        "Document", // a read-only page or a chat transcript, not its box
    };

    /// <summary>
    /// Whether typing may land somewhere when the focus is on something that isn't a known text box. Web pages (browsers,
    /// Claude, other Electron apps) always report their boxes, so anything else there takes no text. Elsewhere panes,
    /// terminals and custom controls are left alone: they may take typing in their own way.
    /// </summary>
    /// <param name="controlType">UI Automation control type without its prefix, e.g. "Group".</param>
    /// <param name="className">Its window class: the desktop and the taskbar are panes, but never take typing.</param>
    public static bool MayTakeTyping(string controlType, string framework, string className = "") =>
        framework != "Chrome" && !NotForTyping.Contains(controlType) && !Shell.Contains(className);

    private static readonly HashSet<string> Shell = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "SHELLDLL_DefView", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
    };

    /// <summary>A browser's address bar.</summary>
    public static bool IsAddressBar(BoxInfo b) =>
        new[] { "omnibox", "urlbar" }.Any(w => b.Class.Contains(w, StringComparison.OrdinalIgnoreCase))
        || b.Name.StartsWith("Address and search", StringComparison.OrdinalIgnoreCase)
        || b.Name.StartsWith("Search with ", StringComparison.OrdinalIgnoreCase) && b.Name.Contains("enter address", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The box of a window to type into: the one like <paramref name="last"/> (apps rebuild their boxes, so the one you
    /// were in may be gone), else the biggest that isn't an address or search box. -1 when there is none.
    /// </summary>
    public static int Pick(IReadOnlyList<BoxInfo> boxes, BoxInfo? last)
    {
        if (last is { } l)
        {
            var same = Enumerable.Range(0, boxes.Count).Where(i => boxes[i].Class == l.Class)
                .OrderByDescending(i => boxes[i].Name == l.Name)
                .ThenBy(i => Math.Abs(boxes[i].X - l.X) + Math.Abs(boxes[i].Y - l.Y)).ToList();
            if (same.Count > 0) return same[0];
        }
        return Enumerable.Range(0, boxes.Count).Where(i => !IsSearch(boxes[i]))
            .OrderByDescending(i => boxes[i].Width * boxes[i].Height).DefaultIfEmpty(-1).First();
    }

    private static bool IsSearch(BoxInfo b) =>
        new[] { "omnibox", "urlbar", "search", "address", "find" }.Any(w =>
            b.Class.Contains(w, StringComparison.OrdinalIgnoreCase) || b.Name.Contains(w, StringComparison.OrdinalIgnoreCase));
}
