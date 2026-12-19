#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace EnhancedReactorAI;

internal sealed partial class DebugOverlay
{
    private static readonly Color Back = new(9, 19, 29, 230);
    private static readonly Color Cyan = new(95, 219, 244);
    private static readonly Color Green = new(134, 236, 169);
    private static readonly Color Amber = new(255, 208, 106);
    private static readonly Color Dim = new(170, 191, 205);
    private static int LineHeight => (int)Math.Ceiling(GUIStyle.SmallFont.MeasureString("Ag").Y) + 3;
    private static Vector2 Project(Vector2 world) => GameMain.GameScreen.Cam.WorldToScreen(world);
    private static void Fill(SpriteBatch batch, Rectangle rect, Color color) =>
        GUI.DrawRectangle(batch, rect, color, isFilled: true);

    private static void Text(SpriteBatch batch, int x, int y, string text, Color tint) =>
        GUI.DrawString(batch, new Vector2(x, y), text, tint, font: GUIStyle.SmallFont);

    private static void Line(SpriteBatch batch, Vector2 start, Vector2 end, Color tint, float width = 1)
    {
        if (Vector2.DistanceSquared(start, end) > 0.25f) { GUI.DrawLine(batch, start, end, tint, width); }
    }

    private static void Dashed(SpriteBatch batch, Vector2 from, Vector2 to, Color tint)
    {
        int count = Math.Clamp((int)(Vector2.Distance(from, to) / 12), 1, 180);
        for (int i = 0; i < count; i++)
        {
            Line(batch, Vector2.Lerp(from, to, (float)i / count), Vector2.Lerp(from, to, (i + 0.55f) / count), tint, 2);
        }
    }

    private static void Diamond(SpriteBatch batch, Vector2 p, Color tint)
    {
        var x = new Vector2(6, 0);
        var y = new Vector2(0, 6);
        Line(batch, p - x, p - y, tint, 2);
        Line(batch, p - y, p + x, tint, 2);
        Line(batch, p + x, p + y, tint, 2);
        Line(batch, p + y, p - x, tint, 2);
    }

    private static void Cross(SpriteBatch batch, Vector2 p)
    {
        Line(batch, p - new Vector2(6), p + new Vector2(6), Color.Red, 3);
        Line(batch, p + new Vector2(-6, 6), p + new Vector2(6, -6), Color.Red, 3);
    }

    private static Color NodeColor(float priority) => priority switch
    {
        <= 0 => Color.LightGray,
        <= RadiationRoutePlanner.StartWithdrawal => Green,
        < 45 => Color.Yellow,
        < 60 => Color.Orange,
        < RadiationRoutePlanner.MaximumAvoidance => Color.Red,
        _ => Color.Violet
    };

    private void DrawNodes(SpriteBatch batch, DebugSnapshot.Bot bot, Rectangle screen, Point mouse)
    {
        foreach (var (node, value) in bot.Nodes)
        {
            if (node.Removed) { continue; }
            var p = Project(node.WorldPosition);
            if (!screen.Contains(p.ToPoint())) { continue; }
            float priority = value.Priority(bot.Risk);
            var color = NodeColor(priority);
            Fill(batch, new((int)p.X - 5, (int)p.Y - 5, 10, 10), Back);
            Fill(batch, new((int)p.X - 3, (int)p.Y - 3, 6, 6), color);
            if (node == bot.Current) { Diamond(batch, p, Cyan); }
            if (node == bot.Refuge) { Diamond(batch, p, Color.White); }
            if (full && (node == bot.Current || node == bot.Refuge || Vector2.DistanceSquared(p, mouse.ToVector2()) < 225))
            {
                Text(batch, (int)p.X + 7, (int)p.Y + 6, $"#{node.ID}  {value.Level:F2} / {priority:F1}", color);
            }
        }
    }

    private static void DrawPath(SpriteBatch batch, DebugSnapshot.Bot bot, bool focus)
    {
        var start = Project(bot.Npc.WorldPosition);
        var previous = start;
        if (bot.AI.PathSteering?.CurrentPath is { } path)
        {
            for (int i = Math.Max(0, path.CurrentIndex); i < path.Nodes.Count; i++)
            {
                var node = path.Nodes[i];
                if (node.Removed) { break; }
                var point = Project(node.WorldPosition);
                var color = Cyan;
                if (bot.Nodes.TryGetValue(node, out var exposure) && exposure.Level > 0)
                {
                    color = NodeColor(exposure.Priority(bot.Risk));
                }
                Line(batch, previous, point, focus ? color : color * 0.48f, focus ? 3 : 1);
                if (i == path.CurrentIndex) { Fill(batch, new((int)point.X - 3, (int)point.Y - 3, 6, 6), Color.Yellow); }
                previous = point;
            }
            if (path.Unreachable) { Cross(batch, previous); }
            else if (previous != start) { Diamond(batch, previous, Color.White); }
        }
    }

    private sealed record Label(object Key, Vector2 Anchor, string Title, string Info, Color Tint, int Offset);
    private Rectangle hoveredLabel;

    private void Render(SpriteBatch batch, DebugSnapshot data, DebugTelemetry log, Point mouse, bool click, int delta)
    {
        int width = GameMain.GraphicsWidth, height = GameMain.GraphicsHeight;
        int line = LineHeight;
        var screen = new Rectangle(0, 0, width, height);
        var labels = new List<Label>();
        object? over = null;
        var focus = pinned ?? hover;
        var selected = data.Bots.FirstOrDefault(b => b.Npc == focus);
        foreach (var bot in data.Bots)
        {
            if (bot.Npc.Removed) { continue; }
            var anchor = Project(bot.Npc.WorldPosition);
            bool highlighted = bot == selected || focus is ThreatKey key && bot.Known.Any(t => t.Key == key) ||
                bot.Job?.Target != null && Equals(bot.Job.Target, focus);
            if (!highlighted && !screen.Contains(anchor.ToPoint())) { continue; }
            if (layers.Contains("paths")) { DrawPath(batch, bot, highlighted); }
            if (!layers.Contains("npc")) { continue; }
            string goal = bot.Objectives.Length switch
            {
                _ when !full && bot.Job != null => TaskName(bot.Job.Kind),
                0 => "Idle",
                _ when !full => bot.Objectives[^1].Split(' ')[0],
                1 => bot.Objectives[0],
                _ => $"{bot.Objectives[0]} > {bot.Objectives[^1]}"
            };
            var info = full && bot.Job is { } job ? $"{job.Kind} #{job.Target?.ID} / {job.Step}" : "";
            labels.Add(new(bot.Npc, anchor, $"{DebugTelemetry.Name(bot.Npc)}  |  {goal}", info,
                highlighted ? Amber : bot.Job == null ? Dim : Cyan, (int)(GameMain.GameScreen.Cam.Zoom * 65) + 8));
        }
        if (layers.Contains("nodes") && selected != null) { DrawNodes(batch, selected, screen, mouse); }
        if (layers.Contains("threats"))
        {
            foreach (var marker in data.Markers)
            {
                if (marker.Position is not { } world) { continue; }
                var point = Project(world);
                bool highlighted = Equals(marker.Key, focus) || selected?.Job?.Target == marker.Key.Entity && marker.Key.Entity != null;
                var tint = highlighted ? Amber : marker.Tint;
                float radius = marker.Radius * GameMain.GameScreen.Cam.Zoom;
                if (radius > 0 && !marker.Cleared && point.X + radius >= 0 && point.X - radius <= width &&
                    point.Y + radius >= 0 && point.Y - radius <= height)
                {
                    var previous = point + new Vector2(radius, 0);
                    for (int i = 1; i <= 64; i++)
                    {
                        float angle = i * MathF.PI / 32;
                        var end = point + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
                        Line(batch, previous, end, tint * (highlighted ? 0.83f : 0.32f), highlighted ? 2 : 1);
                        previous = end;
                    }
                }
                Diamond(batch, point, tint);
                labels.Add(new(marker.Key, point, $"{marker.Title}  |  {marker.Detection?.Level}",
                    $"{marker.State}   Known by {marker.Witnesses.Length}/{data.Bots.Length}", tint, 14));
            }
            if (selected != null)
            {
                foreach (var known in selected.Known)
                {
                    if (known.Place is not { } place) { continue; }
                    var memory = Project(place.WorldPosition);
                    var actual = data.Markers.FirstOrDefault(m => m.Key == known.Key)?.Position;
                    if (actual != null && Vector2.DistanceSquared(place.WorldPosition, actual.Value) < 100) { continue; }
                    if (actual != null) { Dashed(batch, memory, Project(actual.Value), Amber * 0.6f); }
                    Diamond(batch, memory, Amber);
                    Text(batch, (int)memory.X + 8, (int)memory.Y, $"Memory #{known.Key.Entity?.ID}", Amber);
                }
            }
        }
        bool detailed = full || focus != null;
        var panel = Rectangle.Empty;
        List<Row>? rows = null;
        if (layers.Contains("tasks") || layers.Contains("history") || focus != null)
        {
            var limit = PanelBounds(width, height, line, int.MaxValue, detailed);
            rows = PanelRows(batch, limit, data, log, focus, line);
            panel = PanelBounds(width, height, line, rows.Count, detailed);
            // A growing hover preview must not push its own label away from the cursor.
            if (pinned == null && hover != null && (panel.Intersects(hoveredLabel) || panel.Contains(mouse)))
            {
                panel.X = 12;
            }
        }
        hoveredLabel = Rectangle.Empty;
        var used = new List<Rectangle>();
        foreach (var label in labels.OrderByDescending(l => Equals(l.Key, pinned)))
        {
            var anchor = label.Anchor.ToPoint();
            if (!screen.Contains(anchor)) { continue; }
            bool single = label.Info.Length == 0;
            int w = Math.Min(single && !full ? 280 : 370, (int)Math.Max(GUIStyle.SmallFont.MeasureString(label.Title).X,
                single ? 0 : GUIStyle.SmallFont.MeasureString(label.Info).X) + 18);
            int h = line * (single ? 1 : 2) + 6;
            var rect = new Rectangle(0, Math.Clamp(anchor.Y - label.Offset - h, 4, height - h - 4), w, h);
            int Left(int top)
            {
                bool beside = top < panel.Bottom && top + h > panel.Top;
                int left = beside && panel.Left == 12 ? panel.Right + 6 : 4;
                int right = beside && panel.Left > 12 ? panel.Left - 6 : width - 6;
                return Math.Clamp(anchor.X - w / 2, left, Math.Max(left, right - w));
            }
            rect.X = Left(rect.Y);
            for (int i = 1; i <= 12 && used.Any(r => r.Intersects(rect)); i++)
            {
                rect.Y = i <= 6 ? rect.Y - h - 3 : anchor.Y + 12 + (i - 7) * (h + 3);
                if (rect.Y < 4) { i = 6; rect.Y = anchor.Y + 12; }
                if (rect.Bottom >= height) { break; }
                rect.X = Left(rect.Y);
            }
            if (Vector2.DistanceSquared(label.Anchor, mouse.ToVector2()) < 225) { over ??= label.Key; }
            if (rect.Bottom >= height || used.Any(r => r.Intersects(rect))) { continue; }
            used.Add(rect);
            if (rect.Contains(mouse))
            {
                over = label.Key;
                hoveredLabel = rect;
            }
            Line(batch, label.Anchor, new Vector2(rect.Center.X, rect.Center.Y), label.Tint * 0.5f);
            Fill(batch, rect, Back);
            Fill(batch, new(rect.X, rect.Y, 3, h), label.Tint);
            Text(batch, rect.X + 8, rect.Y + 3, Fit(label.Title, w - 14), label.Tint);
            if (!single) { Text(batch, rect.X + 8, rect.Y + 3 + line, Fit(label.Info, w - 14), Color.White); }
        }
        if (rows != null)
        {
            var hit = DrawPanel(batch, panel, rows, line, mouse, delta);
            if (panel.Contains(mouse))
            {
                if (click && mouse.Y >= panel.Bottom - line - 8)
                {
                    if (SaveButton(panel, line).Contains(mouse)) { Diagnostics.Command(new[] { "save" }); }
                    else { ToggleLayer("history"); }
                    return;
                }
                over = click ? hit : null;
            }
        }
        if (click) { Pin(Equals(pinned, over) ? null : over); }
        else if (pinned == null && !Equals(hover, over)) { scroll = 0; }
        hover = click ? null : over;
    }

    private static string Fit(string value, int width)
    {
        if (GUIStyle.SmallFont.MeasureString(value).X <= width) { return value; }
        int end = 0, upper = value.Length;
        while (upper - end > 1)
        {
            int mid = (end + upper) / 2;
            if (GUIStyle.SmallFont.MeasureString(value[..mid] + "...").X <= width) { end = mid; }
            else { upper = mid; }
        }
        return value[..end] + "...";
    }
}
#endif
