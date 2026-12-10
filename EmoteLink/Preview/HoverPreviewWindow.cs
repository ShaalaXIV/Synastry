using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace EmoteLink.Preview;

/// <summary>
/// The hover preview card, beside the mouse like a tooltip: the hovered animation's name, the game's
/// preview of you playing it, how it is played and how old the snapshot is. It takes no input, so it
/// never blocks the list under it, and it goes as soon as the mouse moves.
/// </summary>
internal sealed class HoverPreviewWindow : Window
{
    private const float CardWidth = 300f;
    private const float ImageHeight = 270f;
    private const float FromMouse = 20f;

    private readonly HoverPreviewService preview;
    private Vector2 lastSize;

    public HoverPreviewWindow(HoverPreviewService preview)
        : base("Synastry preview###SynastryHoverPreview",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.preview = preview;
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
        DisableWindowSounds = true;
    }

    public override void PreOpenCheck() => IsOpen = preview.ShowCard;

    public override void PreDraw()
    {
        Theme.Push();
        var s = Theme.Scale;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f, 4f) * s);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Theme.Ink);
        ImGui.PushStyleColor(ImGuiCol.Border, Theme.HairlineStrong);

        // Below and right of the mouse, flipped to the other side where it would leave the screen.
        var width = CardWidth * s;
        var height = lastSize.Y > 0f ? lastSize.Y : (ImageHeight + 110f) * s;
        var viewport = ImGui.GetMainViewport();
        var min = viewport.Pos;
        var max = viewport.Pos + viewport.Size;
        var mouse = preview.Anchor;
        var gap = FromMouse * s;
        var x = mouse.X + gap + width <= max.X ? mouse.X + gap : mouse.X - gap - width;
        var y = mouse.Y + gap + height <= max.Y ? mouse.Y + gap : mouse.Y - gap - height;
        ImGui.SetNextWindowPos(new Vector2(Math.Clamp(x, min.X, max.X - width), Math.Clamp(y, min.Y, max.Y - height)),
            ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(width, 0), ImGuiCond.Always);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(2);
        Theme.Pop();
    }

    public override void Draw()
    {
        if (preview.Current is not { } request) return;
        // Above Synastry's window even after a click there brought that window forward.
        ImGuiP.BringWindowToDisplayFront(ImGuiP.GetCurrentWindow());

        var s = Theme.Scale;
        var width = CardWidth * s;
        var draw = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();

        // Header: the animation's name and "Preview", and the role when the hover picked one.
        var pad = new Vector2(12f, 9f) * s;
        ImGui.SetCursorScreenPos(origin + pad);
        ImGui.BeginGroup();
        var quiet = ImGui.CalcTextSize("Preview").X;
        using (Theme.HeadingFont())
            ImGui.TextUnformatted(Theme.Truncate(request.Title, width - pad.X * 2f - quiet - 12f * s));
        var headerLine = ImGui.GetItemRectMax().Y;
        draw.AddText(new Vector2(origin.X + width - pad.X - quiet, headerLine - ImGui.GetTextLineHeight() - 2f * s),
            ImGui.GetColorU32(Theme.Faint), "Preview");
        if (request.Couple)
            ImGui.TextColored(Theme.Ash, Theme.Truncate($"{request.Role.Label}, on you", width - pad.X * 2f));
        ImGui.EndGroup();
        var headerBottom = ImGui.GetItemRectMax().Y + 8f * s;
        Theme.HorizontalLine(draw, new Vector2(origin.X, headerBottom), width);

        // The picture.
        var imageTop = new Vector2(origin.X, headerBottom + 1f * s);
        var imageSize = new Vector2(width, ImageHeight * s);
        draw.AddRectFilled(imageTop, imageTop + imageSize, ImGui.GetColorU32(Theme.Raised));
        DrawPicture(draw, imageTop, imageSize);
        DrawOverlay(draw, imageTop, imageSize);
        Theme.HorizontalLine(draw, new Vector2(origin.X, imageTop.Y + imageSize.Y), width);

        // Played as, your look, and a line on what the preview can't show.
        ImGui.SetCursorScreenPos(new Vector2(origin.X + 12f * s, imageTop.Y + imageSize.Y + 9f * s));
        ImGui.BeginGroup();
        ImGui.PushTextWrapPos(origin.X + width - 12f * s - ImGui.GetWindowPos().X);
        var plan = preview.Plan;
        Row("Played as", plan is null || plan.PlayedAs.Length == 0 ? "..." : plan.PlayedAs);
        Row("Your look", preview.LookText.Length == 0 ? "..." : preview.LookText);
        if (plan?.Note is { Length: > 0 } note)
        {
            ImGui.Dummy(new Vector2(0, 2f * s));
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Faint);
            ImGui.TextWrapped(note);
            ImGui.PopStyleColor();
        }
        ImGui.PopTextWrapPos();
        ImGui.EndGroup();
        ImGui.SetCursorScreenPos(new Vector2(origin.X, ImGui.GetItemRectMax().Y + 10f * s));
        ImGui.Dummy(new Vector2(width, 0));
        lastSize = ImGui.GetWindowSize();
    }

    private void DrawPicture(ImDrawListPtr draw, Vector2 top, Vector2 area)
    {
        if (preview.Image == 0 || preview.Stage is PreviewStage.Paused or PreviewStage.Unavailable) return;
        // The view's texture keeps its own shape: fit it inside the area, centred.
        var size = preview.ImageSize;
        if (size.X <= 0f || size.Y <= 0f) return;
        var scale = MathF.Min(area.X / size.X, area.Y / size.Y);
        var shown = size * scale;
        var at = top + (area - shown) * 0.5f;
        var alpha = preview.Stage is PreviewStage.Loading or PreviewStage.Dressing ? 0.3f : 1f;
        draw.AddImage(new ImTextureID(preview.Image), at, at + shown, Vector2.Zero, preview.ImageUvMax,
            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)));
    }

    private void DrawOverlay(ImDrawListPtr draw, Vector2 top, Vector2 area)
    {
        var (title, line) = preview.Stage switch
        {
            PreviewStage.Dressing => ("Putting on your look", "Your collection and your Glamourer look."),
            PreviewStage.Loading => ("Loading the animation", "About half a second."),
            PreviewStage.Paused => ("Preview paused", preview.StageText),
            PreviewStage.Unavailable => ("No preview", preview.StageText),
            PreviewStage.Failed => ("Can't preview this one", preview.StageText),
            _ => ("", "")
        };
        if (title.Length == 0) return;
        var s = Theme.Scale;
        var wrap = area.X - 40f * s;
        var lineSize = ImGui.CalcTextSize(line, false, wrap);
        // Loading sits at the top so the figure stays in view; a pause or a problem sits in the middle.
        var middle = preview.Stage is PreviewStage.Paused or PreviewStage.Unavailable or PreviewStage.Failed;
        var block = ImGui.GetTextLineHeight() + 4f * s + lineSize.Y;
        var y = middle ? top.Y + (area.Y - block) * 0.5f : top.Y + 16f * s;
        var titleWidth = ImGui.CalcTextSize(title).X;
        draw.AddText(new Vector2(top.X + (area.X - titleWidth) * 0.5f, y), ImGui.GetColorU32(Theme.Bone), title);
        if (line.Length == 0) return;
        var lineTop = y + ImGui.GetTextLineHeight() + 4f * s;
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(top.X + (area.X - MathF.Min(lineSize.X, wrap)) * 0.5f, lineTop),
            ImGui.GetColorU32(Theme.Ash), line, wrap);
    }

    private static void Row(string label, string value)
    {
        var s = Theme.Scale;
        var start = ImGui.GetCursorPosX();
        ImGui.TextColored(Theme.Ash, label);
        ImGui.SameLine(start + 72f * s);
        ImGui.TextUnformatted(value);
    }
}
