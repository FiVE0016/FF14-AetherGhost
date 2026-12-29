using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace LocalToolkit.WinMan;

// Dalamud owns all the shared wraps. Resolve them only in the current Draw callback.
internal sealed class OverviewArt(ITextureProvider provider, IPluginLog log)
{
    private long retryAt;

    private IDalamudTextureWrap? Load(string file, uint jobIcon = 0)
    {
        if (Environment.TickCount64 < retryAt) return null;
        try
        {
            var asset = jobIcon == 0
                ? provider.GetFromManifestResource(typeof(OverviewArt).Assembly, file)
                : provider.GetFromGameIcon(new GameIconLookup(jobIcon, hiRes: true));
            return asset.GetWrapOrDefault();
        }
        catch (Exception e)
        {
            retryAt = Environment.TickCount64 + 10000;
            log.Warning("界面美术暂不可用，保留文字和开关。{Error}", DiagnosticPrivacy.Error(e));
            return null;
        }
    }

    internal IDalamudTextureWrap? Welcome => Load("LocalToolkit.Art.Welcome.png");
    internal IDalamudTextureWrap? Hero => Load("LocalToolkit.Art.Overview.png");
    internal IDalamudTextureWrap? Brand => Load("LocalToolkit.Art.Brand.png");

    internal void Symbol(int index, Vector2 center, float size, uint tint)
    {
        if (Load("LocalToolkit.Art.Symbols.png") is not { } symbols) return;
        var cell = new Vector2(1f / 8, 1f / 3);
        var uv = new Vector2(index % 8, index / 8) * cell;
        var d = new Vector2(size * .5f);
        ImGui.GetWindowDrawList().AddImage(symbols.Handle, center - d, center + d, uv, uv + cell, tint);
    }

    // Six shortcuts, the bard's lyre and the navigation compass on the original atlas.
    private static readonly (int X, int Y, int R, int B)[] Cells =
    [
        (16,13,414,402), (427,13,826,400), (838,21,1233,393),
        (19,417,415,807), (432,421,817,799), (850,422,1223,799),
        (16,823,414,1206), (429,821,825,1209),
    ];

    internal void Glyph(int index, Vector2 center, float width)
    {
        if (Load("LocalToolkit.Art.Glyphs.png") is not { } sheet) return;
        var (x, y, r, b) = Cells[index];
        var d = new Vector2(width, width * (b - y) / (r - x)) * .5f;
        var extent = new Vector2(sheet.Width, sheet.Height);
        ImGui.GetWindowDrawList().AddImage(sheet.Handle, center - d, center + d,
            new Vector2(x, y) / extent, new Vector2(r, b) / extent, GhostUi.ArtTint);
    }

    internal void Job(uint id, uint icon, Vector2 center, float side)
    {
        if (id == 23) { Glyph(6, center, side); return; }
        if (icon == 0 || Load("", icon) is not { } job) { Symbol(0, center, side * .53f, GhostUi.Ice); return; }
        var d = new Vector2(side * .46f);
        ImGui.GetWindowDrawList().AddImage(job.Handle, center - d, center + d, GhostUi.ArtTint);
    }
}

internal static class GhostUi
{
    // ImDrawList colors are ABGR.
    internal const uint Ice = 0xEDDBC055, White = 0xF2EFE1D0, Muted = 0xE3BCA58E, Text = 0xEBE0CBAC;
    internal const uint Green = 0xEAB7C259, Gold = 0xED75ADD6, Line = 0xA26C4A2E, Panel = 0x70291206;
    internal const uint Light = 0xA84A2C10, Edge = 0xB9976937, Inactive = 0xAC705746;
    internal const uint ArtTint = 0xCCEDDBCC, BannerTint = 0xC9EBDBCA, LogoTint = 0xD8EEDBCD;
    internal const uint Track = 0xD484610D, TrackOff = 0xB4513722, Knob = 0xEEEDDA98;
    internal static float Em => ImGui.GetFontSize();

    internal static Vector2 Pixel(Vector2 p) => new(MathF.Round(p.X), MathF.Round(p.Y));

    // Use the user's current baked font. Scaling the bitmap to make small
    // captions wastes the original strokes of complex Chinese characters.
    internal static void Label(Vector2 leftCenter, string text, uint color, float width)
    {
        if (width <= 0 || string.IsNullOrEmpty(text)) return;
        var draw = ImGui.GetWindowDrawList();
        var size = ImGui.CalcTextSize(text);
        var start = Pixel(leftCenter - new Vector2(0, size.Y * .5f));
        if (size.X <= width) { draw.AddText(start, color, text); return; }
        draw.PushClipRect(start - new Vector2(0, 2), start + new Vector2(width, size.Y + 3), true);
        try { draw.AddText(start, color, text); }
        finally { draw.PopClipRect(); }
    }

    internal static void SectionLine(string label, bool prominent)
    {
        var p = ImGui.GetCursorScreenPos();
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        var f = Em;
        var h = MathF.Ceiling(f * 1.55f);
        var middle = p.Y + h * .5f;
        var d = ImGui.GetWindowDrawList();
        ImGui.Dummy(new Vector2(width, h));
        var indent = prominent ? .72f * f : 0;
        if (prominent)
            d.AddRectFilled(Pixel(new(p.X, middle - f * .47f)), Pixel(new(p.X + Math.Max(2, f * .17f), middle + f * .47f)), Ice);
        Label(new(p.X + indent, middle), label, prominent ? White : Muted, width - indent);
        var start = p.X + indent + ImGui.CalcTextSize(label).X + .83f * f;
        if (start < p.X + width) d.AddLine(Pixel(new(start, middle)), Pixel(new(p.X + width, middle)), Line);
    }

    internal static void Surface(Vector2 p, Vector2 size, uint fill = Panel, uint border = Line)
    {
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(p, p + size, ToolboxUi.Backdrop(fill), Em * .55f);
        draw.AddRect(p, p + size, border, Em * .55f);
    }

    // Retain keyboard focus and button semantics for custom-drawn controls.
    internal static bool Hit(string id, Vector2 size)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Vector4.Zero);
        try { return ImGui.Button(id, size); }
        finally { ImGui.PopStyleColor(3); }
    }
}
