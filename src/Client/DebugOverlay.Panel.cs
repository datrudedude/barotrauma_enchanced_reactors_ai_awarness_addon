#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using static EnhancedReactorAI.DebugTelemetry;

namespace EnhancedReactorAI;

internal sealed partial class DebugOverlay
{
    private readonly record struct Row(string Text, Color Color, object? Target = null);

    private static string TaskName(ResponseTaskKind kind) => kind switch
    {
        ResponseTaskKind.GeigerAvoidance or ResponseTaskKind.RodAvoidance => "Avoid radiation",
        ResponseTaskKind.RodCleanup => "Collect rod",
        ResponseTaskKind.CounterPickup => "Get counter",
        ResponseTaskKind.Treatment => "Decontaminate",
        ResponseTaskKind.Firefighting => "Fight fire",
        _ => kind.ToString()
    };

    private static Rectangle PanelBounds(int width, int height, int line, int rows, bool detailed)
    {
        int w = Math.Min(detailed ? 420 : 300, width / 3);
        int limit = height * (detailed ? 60 : 35) / 100;
        int capacity = Math.Max(1, (limit - 20) / line - 2);
        return new Rectangle(width - w - 12, 58, w, 20 + (Math.Min(rows, capacity) + 2) * line);
    }

    private List<Row> PanelRows(SpriteBatch batch, Rectangle bounds, DebugSnapshot data, DebugTelemetry log,
        object? focus, int line)
    {
        var rows = new List<Row>();
        int width = bounds.Width - 20;
        void Single(string message, Color color, object? target = null) =>
            rows.Add(new(Fit(message, width), color, target));
        void Add(string message, Color color, object? target = null)
        {
            while (GUIStyle.SmallFont.MeasureString(message).X > width)
            {
                int end = Fit(message, width).Length - 3;
                if (end < 4) { break; }
                int split = message.LastIndexOf(' ', end);
                if (split < end / 2) { split = end; }
                rows.Add(new(message[..split], color, target));
                message = "  " + message[split..].TrimStart();
            }
            rows.Add(new(message, color, target));
        }

        var bot = data.Bots.FirstOrDefault(b => Equals(b.Npc, focus));
        var marker = data.Markers.FirstOrDefault(m => Equals(m.Key, focus));
        var source = marker?.Key.Entity ?? bot?.Job?.Target ?? focus as Entity;
        if (bot != null)
        {
            Add($"{Name(bot.Npc)}   {bot.Npc.Info?.Job?.Prefab.Identifier}", Amber);
            Add("AI  " + string.Join(" > ", bot.Objectives), Color.White);
            Add("Roots  " + string.Join(", ", bot.Roots), Dim);
            Add($"Order  {bot.Order}    Risk factor  {bot.Risk:F2}", Dim);
            foreach (var entry in tasks.AssignmentDetails(bot.Npc)) { Add(entry, Dim); }
            foreach (var (target, pending) in log.Decisions)
            {
                if (!pending.Workers.Contains(bot.Npc) && pending.Candidates.TryGetValue(bot.Npc, out var option))
                {
                    Add($"{pending.Kind} #{target.ID} / {option.Outcome}", Dim, target);
                }
            }
            if (bot.Job is { } job)
            {
                Add($"{job.Kind} / {job.Step}", Cyan);
                Add($"Target  {Name(job.Target)}", Color.White);
                foreach (var resource in job.Resources) { Add($"Reserved  {Name(resource)}", Dim); }
                if (job.Plan is { } plan)
                {
                    double limit = job.Kind == ResponseTaskKind.RodCleanup ? RouteProfile.Cleanup.Limit :
                        job.Target == bot.Npc ? RouteProfile.Shower.Limit : RouteProfile.Spray.Limit;
                    Add($"Cost {plan.Cost:F1}    Exposure {plan.Exposure:F1}/{limit}", Green);
                    foreach (var route in plan.Routes)
                    {
                        Add($"  {Name(route.Travel.Target as Entity)}  +{route.Exposure:F1}", Green);
                    }
                }
            }
            Add("Gear  " + bot.Equipment, Dim);
            Add($"KNOWN THREATS    {bot.Known.Length}", Cyan);
            foreach (var known in bot.Known)
            {
                double level = known.Level == RadiationLevel.Quiet ? 0 : 1 << ((int)known.Level - 1);
                Add($"{Name(known.Key.Entity)}  {known.Level} x risk = {level * bot.Risk:F2} / {known.Place?.Room.DisplayName.Value}", Amber, known.Key);
                Add(Observation(log, bot.Npc, known.Key), Dim, known.Key);
            }
        }
        if (marker != null)
        {
            Add($"{marker.Title}   {marker.State}", marker.Tint);
            Add($"{marker.Key.Kind}   Range {marker.Radius:F0}   {marker.Detection?.Level}", Dim);
            foreach (var witness in marker.Witnesses)
            {
                var memory = witness.Known.First(k => k.Key == marker.Key);
                Add($"{Name(witness.Npc)} / {memory.Place?.Room.DisplayName.Value}", Color.White, witness.Npc);
                Add(Observation(log, witness.Npc, marker.Key), Dim, witness.Npc);
            }
        }
        if (source != null && log.Decisions.TryGetValue(source, out var decision))
        {
            Add($"{decision.Kind}   #{source.ID}    CANDIDATES", Cyan);
            foreach (var (npc, candidate) in decision.Candidates.OrderBy(pair => pair.Value.Rank).ThenBy(pair => pair.Key.ID))
            {
                var tint = decision.Workers.Contains(npc) ? Green : candidate.Outcome.StartsWith("rejected") ? Color.Salmon : Dim;
                Add(Name(npc) + (candidate.Rank is { } rank ? $"   rank {rank:F3}" : ""), tint, npc);
                Add("  " + candidate.Outcome, tint, npc);
                if (candidate.Route.Length > 0) { Add("  " + candidate.Route, Dim, npc); }
                if (layers.Contains("paths") && candidate.Blocked is { Removed: false } blocked)
                {
                    Cross(batch, Project(blocked.WorldPosition));
                }
            }
        }
        if (layers.Contains("tasks"))
        {
            int active = data.Jobs.Length + data.Confirming.Length;
            var waiting = log.Decisions.Where(p => p.Value.Workers.Count == 0).ToArray();
            if (full) { Add($"ACTIVE    {active}", Cyan); }
            else { Single($"Active  {active}       Waiting  {waiting.Length}", Cyan); }
            foreach (var job in data.Confirming)
            {
                Single($"Rod #{job.Rod.ID} / Confirm transfer", Dim, new ThreatKey(RadiationThreatKind.ExposedRod, job.Rod));
            }
            foreach (var job in data.Jobs.OrderBy(j => j.Npc.ID))
            {
                if (!full)
                {
                    Single($"#{job.Npc.ID}   {TaskName(job.Kind)}", job.Target == source ? Amber : Color.White, job.Npc);
                    continue;
                }
                Add($"{job.Kind} #{job.Target?.ID}   /   {Name(job.Npc)}", job.Target == source ? Amber : Color.White, job.Npc);
                Add("  " + job.Step, Dim, job.Npc);
            }
            if (full) { Add($"WAITING    {waiting.Length}", Amber); }
            foreach (var (entity, pending) in waiting)
            {
                object target = data.Markers.FirstOrDefault(m => m.Key.Entity == entity)?.Key is { } key ? key : entity;
                if (full) { Add($"{pending.Kind} #{entity.ID}   /   {pending.Reason}", Color.White, target); }
                else { Single($"#{entity.ID}   {TaskName(pending.Kind)} / {pending.Reason}", Amber, target); }
            }
        }
        int visible = (bounds.Height - 20) / line - 2;
        if (layers.Contains("history"))
        {
            Add(focus == null ? "DECISIONS" : "RELATED DECISIONS", Cyan);
            foreach (var e in log.History)
            {
                if (focus != null && !(bot != null && e.Npc == bot.Npc.ID) &&
                    !(source != null && e.Source == source.ID) && !(marker?.Key.Entity == null && bot == null && e.Source == null))
                {
                    continue;
                }
                string actor = e.Npc.HasValue ? $" #{e.Npc}" : "";
                string target = e.Source.HasValue ? $" > #{e.Source}" : "";
                string count = e.Count > 1 ? $" x{e.Count}" : "";
                Add($"{TimeSpan.FromSeconds(e.Time):mm\\:ss}{actor}{target}  {e.Text}{count}", Dim);
                if (rows.Count > scroll + visible + 3) { break; }
            }
        }
        return rows;
    }

    private static Rectangle SaveButton(Rectangle bounds, int line)
    {
        int width = (int)GUIStyle.SmallFont.MeasureString("[Save]").X + 20;
        return new Rectangle(bounds.Right - width, bounds.Bottom - line - 8, width, line + 8);
    }

    private object? DrawPanel(SpriteBatch batch, Rectangle bounds, List<Row> rows, int line, Point mouse, int delta)
    {
        int visible = (bounds.Height - 20) / line - 2;
        if (bounds.Contains(mouse)) { scroll += delta * 3; }
        scroll = Math.Clamp(scroll, 0, Math.Max(0, rows.Count - visible));
        Fill(batch, bounds, Back);
        Fill(batch, new(bounds.X, bounds.Y, bounds.Width, 3), Cyan);
        int y = bounds.Top + 9;
        Text(batch, bounds.X + 10, y, pinned == null ? "ERAI   /   LIVE" : "ERAI   /   PINNED", Green);
        object? hit = null;
        for (int i = scroll; i < rows.Count && i < scroll + visible; i++)
        {
            y += line;
            var row = rows[i];
            if (row.Target != null && bounds.Contains(mouse) && mouse.Y >= y && mouse.Y < y + line)
            {
                Fill(batch, new(bounds.X, y, bounds.Width, line), Cyan * 0.2f);
                hit = row.Target;
            }
            Text(batch, bounds.X + 10, y, row.Text, row.Color);
        }
        var save = SaveButton(bounds, line);
        var footer = new Rectangle(bounds.Left, save.Y, bounds.Width - save.Width, save.Height);
        string history = layers.Contains("history") ? "[-] History" : "[+] History";
        if (rows.Count > visible) { history += "     Wheel: scroll"; }
        Text(batch, bounds.X + 10, footer.Y, Fit(history, footer.Width - 10), footer.Contains(mouse) ? Cyan : Dim);
        Text(batch, save.X + 10, save.Y, "[Save]", save.Contains(mouse) ? Cyan : Green);
        return hit;
    }

    private static string Observation(DebugTelemetry log, Character npc, ThreatKey key) =>
        log.Learned.TryGetValue((npc, key), out var record)
            ? $"  {record.Method} / {Timing.TotalTimeUnpaused - record.At:F1}s ago" : "  Observation time unknown";
}
#endif
