using System;

internal sealed class DockSwapCorrector
{
    private const string FileName = "dock-swap.txt";
    private int? mouse, dock, held;
    private DateTime candidateAt, mouseAt, dockAt, savedAt;
    private bool expired, dirty;
    private bool cellB;
    private int? pairedMouse, pairedDock;
    private DateTime pairedAt;

    internal DockSwapCorrector()
    {
        var data = StateStore.Load(FileName);
        mouse = StateStore.Number(data, "lastMousePercent", 1, 100);
        dock = StateStore.Number(data, "lastDockPercent", 1, 100);
        held = StateStore.Number(data, "heldDockPercent", 1, 99);
        mouseAt = StateStore.Timestamp(data, "mouseUtc");
        dockAt = StateStore.Timestamp(data, "dockUtc");
        candidateAt = StateStore.Timestamp(data, "candidateUtc");
        expired = StateStore.Number(data, "expired", 0, 1) == 1;
        cellB = StateStore.Number(data, "mouseB", 0, 1) == 1;
        pairedMouse = StateStore.Number(data, "pairMouse", 1, 100);
        pairedDock = StateStore.Number(data, "pairDock", 1, 100);
        pairedAt = StateStore.Timestamp(data, "pairUtc");
        if (candidateAt == DateTime.MinValue) held = null;
    }

    private static bool Recent(DateTime now, DateTime then)
    {
        return now >= then && (now - then).TotalMinutes <= 10;
    }

    internal void Apply(BatteryStatus s)
    {
        s.MouseCell = cellB ? "B" : "A";
        s.CellPending = held.HasValue;
        DateTime now = s.UpdatedAt;
        int? m = s.RawMouse, d = s.RawDock;
        if (!s.DeviceFound || s.Error != null) return;
        bool changed = false;
        if (!held.HasValue && m.HasValue && mouse.HasValue && dock.HasValue
            && Recent(now, mouseAt) && Recent(now, dockAt)
            && m.Value - mouse.Value > 8 && Math.Abs(m.Value - dock.Value) <= 12)
        {
            Journal.Event("swap_candidate", "poll_id", s.PollId, "previous_mouse", mouse,
                "previous_dock", dock, "mouse", m, "dock", d);
            if (!d.HasValue || d == 100)
            {
                held = mouse;
                candidateAt = now;
                expired = false;
                changed = true;
            }
        }

        if (held.HasValue)
        {
            bool returned = m.HasValue && Math.Abs(m.Value - held.Value) <= 8
                && dock.HasValue && Math.Abs(m.Value - dock.Value) > 12;
            if (returned || d < 100)
            {
                Journal.Event("correction_end", "poll_id", s.PollId,
                    "reason", returned ? "reinserted" : "dock_changed",
                    "seconds", (int)(now - candidateAt).TotalSeconds, "was_expired", expired);
                held = null;
                expired = false;
                changed = true;
            }
            else
            {
                if (!expired && (now < candidateAt || (now - candidateAt).TotalMinutes >= 3))
                {
                    expired = true;
                    changed = true;
                    Journal.Event("correction_timeout", "poll_id", s.PollId);
                }
                // A timeout is not evidence that the replacement has fully charged.
                s.DockEstimated = !expired;
                s.DockUnconfirmed = expired;
                s.DockPercent = expired ? null : held;
            }
        }
        s.CellPending = held.HasValue;
        if (!s.CellPending && m.HasValue && d.HasValue)
        {
            // Exchange labels only if both measurements crossed, not on a mouse jump alone.
            if (pairedMouse.HasValue && pairedDock.HasValue && Recent(now, pairedAt)
                && Math.Abs(pairedMouse.Value - pairedDock.Value) >= 15
                && Math.Abs(m.Value - pairedDock.Value) <= 12 && Math.Abs(d.Value - pairedMouse.Value) <= 12
                && Math.Abs(m.Value - pairedMouse.Value) > 8 && Math.Abs(d.Value - pairedDock.Value) > 8
                && (m.Value - pairedMouse.Value) * (d.Value - pairedDock.Value) < 0)
            {
                SwitchCells(false);
                s.MouseCell = cellB ? "B" : "A";
                changed = true;
            }
            // During a swap the dock can change before the mouse does.
            bool halfSwap = Recent(now, pairedAt) && pairedMouse.HasValue && pairedDock.HasValue
                && Math.Abs(d.Value - pairedDock.Value) >= 15 && Math.Abs(m.Value - pairedMouse.Value) <= 8
                && Math.Abs(d.Value - pairedMouse.Value) <= 12;
            if (!halfSwap)
            {
                pairedMouse = m;
                pairedDock = d;
                pairedAt = now;
            }
        }
        if (m.HasValue)
        {
            changed |= mouse != m;
            mouse = m;
            mouseAt = now;
            dirty = true;
        }
        if (d.HasValue)
        {
            changed |= dock != d;
            dock = d;
            dockAt = now;
            dirty = true;
        }
        dirty |= changed;
        if (changed || (now - savedAt).TotalMinutes >= 3) Flush(now);
    }

    internal void SwitchCells(bool manual)
    {
        cellB = !cellB;
        pairedMouse = pairedDock = null;
        dirty = true;
        Journal.Event(manual ? "cell_manual" : "cell_swap", "mouse_cell", cellB ? "B" : "A");
        if (manual) Flush(DateTime.UtcNow);
    }

    internal void Flush(DateTime now)
    {
        if (!dirty) return;
        savedAt = now;
        dirty = !StateStore.Save(FileName, "lastMousePercent", mouse, "lastDockPercent", dock,
            "mouseUtc", mouseAt.Ticks, "dockUtc", dockAt.Ticks, "heldDockPercent", held,
            "candidateUtc", candidateAt.Ticks, "expired", expired ? 1 : 0, "mouseB", cellB ? 1 : 0,
            "pairMouse", pairedMouse, "pairDock", pairedDock, "pairUtc", pairedAt.Ticks);
    }
}
