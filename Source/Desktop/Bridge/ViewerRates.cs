using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace NxRemotePlay.Client.Bridge;

// Every Bridge Mode viewer gets its own Auto bitrate, and viewers outside this PC's network share one upload budget.
// The console's stream is never changed (the desktop takes anything over USB). A viewer whose allowed rate holds the console's
// stream receives it unchanged; one that cannot is moved to a lower-rate copy that ViewerTranscoder encodes on this PC.
//
// Own rate: lowered (to 80% of what it was receiving) when the viewer reports a standing or growing delay (losses only with
// delay), loss in RTCP, or its queue on this PC grows; raised 8% per calm second up to just past the next stream. Upload budget (viewers outside the LAN only): even split with what a
// weak viewer cannot use going to the others; learned when two or more of them report delay in the same moment (the shared
// upload is full), raised slowly (5% per 15 calm seconds) while they are calm, or fixed by the user's setting. Research: Parsec splits one host total
// evenly (encoder_bitrate), RFC 8382 detects a shared bottleneck from correlated delay; those
// are the references for the rules below.
internal sealed class ViewerRates
{
    // Rates of the lower-rate copies (bits per second). Viewers whose allowed rate falls between two steps share the lower copy.
    internal static readonly uint[] Ladder = { 2_000_000, 3_000_000, 4_500_000, 6_000_000, 8_000_000, 11_000_000, 15_000_000, 20_000_000 };
    internal const uint MinBps = 1_500_000, MaxBps = 80_000_000, StartBudgetBps = 10_000_000;
    internal const long TickMs = 250;

    readonly object gate = new();
    readonly List<ViewerLink> links = new();
    readonly Func<int> userBudgetKbps;
    readonly Action<uint> forceCopyKeyframe;
    readonly Action requestConsoleKeyframe;
    readonly StreamWriter? log;
    // console video bytes per second for the last few seconds (peaks matter: a busy scene is what overflows a link)
    readonly long[] consoleSeconds = new long[4];
    long consoleSecond = -1, lastTick, lastLog, budgetCalmSince, budgetLastDrop;
    uint budget = StartBudgetBps;

    internal ViewerRates(Func<int> userBudgetKbps, Action<uint> forceCopyKeyframe, Action requestConsoleKeyframe, bool writeLog = true)
    {
        this.userBudgetKbps = userBudgetKbps;
        this.forceCopyKeyframe = forceCopyKeyframe;
        this.requestConsoleKeyframe = requestConsoleKeyframe;
        if (writeLog) log = OpenLog();
    }

    internal ViewerLink Add(string kind, bool lan)
    {
        var link = new ViewerLink(this, kind, lan);
        lock (gate) links.Add(link);
        return link;
    }
    internal void Remove(ViewerLink link) { lock (gate) links.Remove(link); }

    // The copy rates some viewer is on or moving to (ViewerTranscoder encodes exactly these).
    internal HashSet<uint> CopiesWanted()
    {
        var wanted = new HashSet<uint>();
        lock (gate) foreach (var l in links) { if (l.Active != 0) wanted.Add(l.Active); if (l.Pending is { } p && p != 0) wanted.Add(p); }
        return wanted;
    }
    internal uint ConsoleBps { get { lock (gate) return ConsoleBpsLocked(); } }
    internal uint BudgetBps { get { lock (gate) return budget; } }
    uint ConsoleBpsLocked()
    {
        long max = 0; foreach (var s in consoleSeconds) max = Math.Max(max, s);
        return (uint)Math.Min(uint.MaxValue, max * 8);
    }

    // Every console video packet, before it is handed to the viewers.
    internal void OnConsoleVideo(int bytes, long nowMs)
    {
        lock (gate)
        {
            long second = nowMs / 1000;
            if (second != consoleSecond)
            {
                if (consoleSecond >= 0) for (long s = consoleSecond + 1; s <= second && s - consoleSecond <= consoleSeconds.Length; s++) consoleSeconds[s % consoleSeconds.Length] = 0;
                consoleSecond = second;
            }
            consoleSeconds[second % consoleSeconds.Length] += bytes;
        }
    }

    // Called often (each published packet is enough); does its work every TickMs.
    internal void Tick(long nowMs)
    {
        List<(uint Source, bool Console)> keyframes = new();
        lock (gate)
        {
            if (nowMs - lastTick < TickMs) return;
            lastTick = nowMs;
            uint console = ConsoleBpsLocked();
            int outside = 0, outsideCongested = 0; ulong outsideSent = 0;
            foreach (var l in links)
            {
                l.UpdateOwn(nowMs, console);
                if (l.Lan) continue;
                outside++; outsideSent += l.SentBps;
                if (l.CongestedThisTick) outsideCongested++;
            }
            LearnBudget(nowMs, outside, outsideCongested, outsideSent);
            Allocate();
            foreach (var l in links)
            {
                var asked = l.ChooseSource(nowMs, console);
                if (asked is { } a) keyframes.Add((a, a == 0));
                l.CongestedThisTick = false;
            }
            WriteLog(nowMs, console);
        }
        foreach (var (source, isConsole) in keyframes)
            if (isConsole) requestConsoleKeyframe(); else forceCopyKeyframe(source);
    }

    void LearnBudget(long nowMs, int outside, int congested, ulong sent)
    {
        int fixedKbps = userBudgetKbps();
        if (fixedKbps > 0) { budget = (uint)Math.Clamp((long)fixedKbps * 1000, MinBps, MaxBps); return; }
        if (outside == 0) return;
        if (outside >= 2 && congested >= 2 && nowMs - budgetLastDrop >= 1000)
        {
            // Two or more viewers outside the LAN slowed down in the same moment: the shared upload is full.
            budget = (uint)Math.Clamp((long)(sent * 85 / 100), (long)MinBps * outside, MaxBps);
            budgetLastDrop = budgetCalmSince = nowMs;
            return;
        }
        if (congested > 0) { budgetCalmSince = nowMs; return; }
        if (outside == 1)
        {
            // One viewer cannot tell its own link from the upload; what it carries calmly is a known-good lower bound.
            foreach (var l in links) if (!l.Lan) budget = Math.Max(budget, Math.Min(l.OwnBps, MaxBps));
            return;
        }
        // Calm and limited by the budget: raise it slowly (5% per 15 s), so a learned upload is probed rarely.
        ulong wants = 0; foreach (var l in links) if (!l.Lan) wants += l.OwnBps;
        if (wants > budget && nowMs - budgetCalmSince >= 15_000)
        {
            budget = (uint)Math.Min(MaxBps, budget * 21L / 20);
            budgetCalmSince = nowMs;
        }
    }

    // LAN viewers get their own rate; viewers outside share the budget, a weak one's unused share going to the others.
    void Allocate()
    {
        var outside = new List<ViewerLink>();
        foreach (var l in links) { if (l.Lan) l.AllowedBps = l.OwnBps; else outside.Add(l); }
        outside.Sort((a, b) => a.OwnBps.CompareTo(b.OwnBps));
        long left = budget;
        for (int i = 0; i < outside.Count; i++)
        {
            long share = left / (outside.Count - i);
            uint allowed = (uint)Math.Max(MinBps, Math.Min(outside[i].OwnBps, share));
            outside[i].AllowedBps = allowed; left -= allowed;
            if (left < 0) left = 0;
        }
    }

    // The highest copy rate at or below `bps` (the lowest copy when nothing fits).
    internal static uint CopyFor(uint bps)
    {
        uint chosen = Ladder[0];
        foreach (var step in Ladder) if (step <= bps) chosen = step;
        return chosen;
    }

    static StreamWriter? OpenLog()
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NX-Remote-Play", "Diagnostics");
            Directory.CreateDirectory(folder);
            var writer = new StreamWriter(Path.Combine(folder, $"viewer-rate-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.csv"));
            writer.WriteLine("utc,viewer,kind,lan,console_kbps,budget_kbps,own_kbps,allowed_kbps,sent_kbps,stream,pending,congested,queue_ms,delay_min_ms,delay_max_ms,nacks,loss_pct");
            writer.Flush();   // an empty file then means no viewer was ever tracked
            return writer;
        }
        catch (Exception) { return null; }
    }
    void WriteLog(long nowMs, uint console)
    {
        if (log is null || nowMs - lastLog < 1000 || links.Count == 0) return;
        lastLog = nowMs;
        try
        {
            foreach (var l in links)
                log.WriteLine($"{DateTime.UtcNow:O},{l.Id},{l.Kind},{(l.Lan ? 1 : 0)},{console / 1000},{budget / 1000},{l.OwnBps / 1000},{l.AllowedBps / 1000},{l.SentBps / 1000}," +
                    $"{(l.Active == 0 ? "console" : (l.Active / 1000).ToString())},{(l.Pending is { } p ? p == 0 ? "console" : (p / 1000).ToString() : "")},{l.CongestedSeconds},{l.MaxQueueMs:F0},{l.DelayMinUs / 1000},{l.DelayMaxUs / 1000},{l.WindowNacks},{l.LossPercent:F1}");
            log.Flush();
            foreach (var l in links) l.ResetWindow();
        }
        catch (IOException) { /* diagnostics never interrupt media */ }
    }
}

// One viewer's rate and which stream it receives. Inputs come from its transport; ViewerRates.Tick acts on them.
internal sealed class ViewerLink
{
    static int nextId;
    readonly ViewerRates owner;
    readonly object gate = new();
    internal readonly int Id = System.Threading.Interlocked.Increment(ref nextId);
    internal readonly string Kind;
    internal volatile bool Lan;
    // 0 = the console's own stream, otherwise the rate of a lower-rate copy.
    internal uint Active;
    internal uint? Pending;
    internal uint OwnBps, AllowedBps, SentBps;
    internal bool CongestedThisTick;
    // Once a stream holds, the viewer stays on it (a stable stream is better than a slightly sharper one that keeps changing;
    // every move costs a keyframe and a visible change). Up: one step, after 30 s without congestion on the current stream.
    // A step up that congests within 15 s goes back and blocks further tries for 5 minutes (10 after a second failure).
    const long UpCalmMs = 30_000, UpFailWindowMs = 15_000, UpBlockMs = 300_000, UpHeldMs = 60_000;
    long sentBytes, sentSince, lastDecrease, calmSince, pendingSince, movedUpAt, movedDownAt, upRetryAt, activeSince, lastCongested;
    int failedUps;
    uint belowUp;   // the stream before the last move up
    // congestion evidence since the last tick: mild signals count, one severe signal is enough
    int mildSignals;
    bool severeSignal, severeThisTick;
    long lastMildTick;
    // window statistics for the log
    internal double MaxQueueMs, LossPercent;
    internal uint DelayMinUs, DelayMaxUs, WindowNacks;
    internal int CongestedSeconds;

    internal ViewerLink(ViewerRates owner, string kind, bool lan)
    {
        this.owner = owner; Kind = kind; Lan = lan;
        OwnBps = lan ? ViewerRates.MaxBps : ViewerRates.StartBudgetBps;
        AllowedBps = OwnBps;
    }

    // UDPM congestion report (every ~250 ms): transit above the best case, smallest and largest, and NACKs in the interval.
    // Losses alone are not congestion: mobile links drop packets at any rate and NACK/FEC repair them; in testing
    // 3-4 NACKs with 30 ms delay moved the viewer down every few seconds. They count only together with a growing delay.
    internal void OnDelayReport(uint excessMinUs, uint excessMaxUs, uint nacks)
    {
        lock (gate)
        {
            DelayMinUs = Math.Max(DelayMinUs, excessMinUs); DelayMaxUs = Math.Max(DelayMaxUs, excessMaxUs); WindowNacks += nacks;
            if (excessMaxUs >= 250_000) severeSignal = true;
            else if (excessMinUs >= 30_000 || excessMaxUs >= 120_000 || (nacks >= 10 && excessMaxUs >= 60_000)) mildSignals++;
        }
    }
    // Time a video packet waited on this PC before it could be sent (TCP back-pressure, pacing or a slow peer).
    internal void OnQueueAge(double ms)
    {
        lock (gate) { MaxQueueMs = Math.Max(MaxQueueMs, ms); if (ms >= 250) severeSignal = true; else if (ms >= 120) mildSignals++; }
    }
    // Fraction of packets the viewer reported lost (RTCP receiver report), 0..1.
    internal void OnLoss(double fraction)
    {
        lock (gate) { LossPercent = Math.Max(LossPercent, fraction * 100); if (fraction >= 0.10) severeSignal = true; else if (fraction >= 0.03) mildSignals++; }
    }
    internal void OnSent(int bytes) { lock (gate) sentBytes += bytes; }

    // Routing for one video packet from `source` (0 = console). Moves to the pending stream on its first keyframe.
    internal bool Accept(uint source, bool keyframe, long nowMs = -1)
    {
        lock (gate)
        {
            if (Pending is { } p && p == source && keyframe)
            {
                // up = back to the console's stream, or to a higher copy
                bool up = p == 0 || (Active != 0 && p > Active);
                if (up) belowUp = Active;
                Active = p; Pending = null;
                long now = nowMs >= 0 ? nowMs : Environment.TickCount64;
                activeSince = now;
                if (up) movedUpAt = now; else movedDownAt = now;
            }
            return source == Active;
        }
    }
    // Rate of what this viewer is receiving now.
    internal uint StreamBps(uint consoleBps) => Active == 0 ? Math.Max(consoleBps, 4_000_000) : Active;

    // The next stream up from a copy: the next copy, or the console's stream when no copy lies below it.
    uint NextUpBps(uint consoleBps, out bool console)
    {
        foreach (var step in ViewerRates.Ladder)
            if (step > Active && step < consoleBps * 95L / 100) { console = false; return step; }
        console = true;
        return Math.Max(consoleBps, 4_000_000);
    }
    // The copy one step below the current one (the lowest copy stays the lowest).
    uint StepDown()
    {
        uint below = ViewerRates.Ladder[0];
        foreach (var step in ViewerRates.Ladder) if (step < Active) below = step;
        return below;
    }

    internal void UpdateOwn(long nowMs, uint consoleBps)
    {
        bool congested;
        lock (gate)
        {
            // congested: one severe signal, or mild signals in two ticks within a second (not a single late burst)
            bool mild = mildSignals > 0;
            congested = severeSignal || (mild && nowMs - lastMildTick <= 1000);
            if (mild) lastMildTick = nowMs;
            severeThisTick = severeSignal;
            mildSignals = 0; severeSignal = false;
            if (sentSince == 0) sentSince = nowMs;
            if (nowMs - sentSince >= 1000)
            {
                SentBps = (uint)Math.Min(uint.MaxValue, sentBytes * 8 * 1000 / (nowMs - sentSince));
                sentBytes = 0; sentSince = nowMs;
            }
        }
        if (activeSince == 0) activeSince = nowMs;
        CongestedThisTick = congested;
        if (congested)
        {
            CongestedSeconds++;
            calmSince = lastCongested = nowMs;
            // Once a move down is under way (or done within 2 s: rates and delays still describe) the old stream's overflow says nothing new: one step per overflow.
            if (nowMs - lastDecrease >= 500 && Pending is null && nowMs - movedDownAt >= 2000)
            {
                uint basis = SentBps > 0 ? Math.Min(OwnBps, SentBps) : OwnBps;
                OwnBps = Math.Max(ViewerRates.MinBps, basis * 4 / 5);
                lastDecrease = nowMs;
            }
            // Just moved up and it congested: back to the stream that worked, and no further try for 5 (then 10) minutes.
            if (movedUpAt != 0 && nowMs - movedUpAt < UpFailWindowMs)
            {
                failedUps = Math.Min(failedUps + 1, 2);
                upRetryAt = nowMs + UpBlockMs * failedUps;
                movedUpAt = 0;
                if (belowUp != 0) OwnBps = Math.Max(OwnBps, belowUp * 10 / 9 + 50_000);
            }
        }
        else if (calmSince == 0) calmSince = nowMs;
        else if (movedUpAt != 0 && nowMs - movedUpAt >= UpHeldMs) { failedUps = 0; movedUpAt = 0; }   // the move up held
        else if (nowMs - calmSince >= 1000)
        {
            // Raised only up to just past the next stream up: a low copy carried calmly says nothing about the console's
            // stream, and an unbounded estimate jumped straight back to it from 2 Mbps.
            uint ceiling = Active == 0 ? Math.Max(SentBps, consoleBps) * 13 / 10 : NextUpBps(consoleBps, out _) * 12 / 10;
            uint grown = (uint)Math.Min(ViewerRates.MaxBps, OwnBps * 108L / 100 + 100_000);
            if (consoleBps == 0 || grown <= ceiling) OwnBps = grown;
            else if (OwnBps < ceiling) OwnBps = ceiling;
            calmSince = nowMs;
        }
    }

    // Decides the stream; returns the source that now needs a keyframe (0 = console), or null.
    internal uint? ChooseSource(long nowMs, uint consoleBps)
    {
        lock (gate)
        {
            uint allowed = AllowedBps;
            uint? want = null;
            if (consoleBps == 0) return null;   // nothing measured yet
            if (Active == 0)
            {
                // The console's stream (its busiest recent second) does not fit: move to a copy.
                if (allowed < consoleBps * 95L / 100) want = ViewerRates.CopyFor(allowed * 9 / 10);
            }
            else
            {
                // Down: one step per congestion (more only on a severe one, or when a shared upload got smaller).
                uint copy = ViewerRates.CopyFor(allowed * 9 / 10);
                uint up = NextUpBps(consoleBps, out bool upIsConsole);
                bool mayRise = nowMs >= upRetryAt && nowMs - lastCongested >= UpCalmMs && nowMs - activeSince >= UpCalmMs;
                if (copy < Active) want = CongestedThisTick && !severeThisTick ? Math.Max(copy, StepDown()) : copy;
                else if (mayRise && upIsConsole && allowed >= consoleBps * 110L / 100) want = 0;
                else if (mayRise && !upIsConsole && allowed * 9L / 10 >= up) want = up;
            }
            if (want is null)
            {
                // Still waiting for a keyframe of the pending stream: ask again every 2 s.
                if (Pending is { } p && nowMs - pendingSince >= 2000) { pendingSince = nowMs; return p; }
                return null;
            }
            if (want == Active) { Pending = null; return null; }
            if (Pending == want) return null;
            Pending = want; pendingSince = nowMs;
            return want;
        }
    }
    internal void ResetWindow()
    {
        lock (gate) { MaxQueueMs = LossPercent = 0; DelayMinUs = DelayMaxUs = WindowNacks = 0; CongestedSeconds = 0; }
    }
    internal void Dispose() => owner.Remove(this);
}

// The bridge's per-viewer video: rates, lower-rate copies, and keyframes for whichever stream a viewer is on.
internal sealed class ViewerVideo : IDisposable
{
    internal readonly ViewerRates Rates;
    readonly ViewerTranscoder copies;
    // A copy packet for the viewers on that copy (source rate, packet, keyframe); set by the session.
    internal Action<uint, Sources.ReceivedPacket, bool>? CopyReady;

    internal ViewerVideo()
    {
        Rates = new ViewerRates(() => 0 /* Auto: no upload setting in the app yet */, bps => copies!.ForceKeyframe(bps), () => KeyframeRequests.Request("viewer moved to the console's stream"));
        copies = new ViewerTranscoder(Rates.CopiesWanted, (source, packet, key) => CopyReady?.Invoke(source, packet, key), () => KeyframeRequests.Request("viewer copy starting"));
    }
    internal string CopyStatus => copies.Status;

    // Every packet from the console, before the viewers get it.
    internal void OnConsolePacket(Sources.ReceivedPacket packet)
    {
        long now = Environment.TickCount64;
        if (packet.Header.IsVideo && !packet.Header.IsScreenshot && !packet.Header.IsError && packet.Buffer is not null)
        {
            Rates.OnConsoleVideo(packet.Buffer.Length, now);
            copies.Feed(packet);
        }
        Rates.Tick(now);
    }
    // A viewer asked for a keyframe of what it receives.
    internal void Keyframe(uint source)
    {
        if (source == 0) KeyframeRequests.Request("viewer asked");
        else copies.ForceKeyframe(source);
    }
    public void Dispose() => copies.Dispose();
}
