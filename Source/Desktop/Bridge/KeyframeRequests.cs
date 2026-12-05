using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace NxRemotePlay.Client.Bridge;

// Over USB the console sends a keyframe only every 240 frames, so the desktop asks for one (USB operation 12)
// when something it serves needs a fresh start: a viewer joining, a viewer that lost its place, or its own decoder after an
// error. One USB session at a time registers here; requests closer than 250 ms together are served by the same keyframe.
internal static class KeyframeRequests
{
    static readonly object gate = new();
    static Func<Task>? sink;
    static object? owner;
    static long lastSent;

    internal static void Attach(object source, Func<Task> send)
    {
        lock (gate) { owner = source; sink = send; lastSent = 0; }
    }

    internal static void Detach(object source)
    {
        lock (gate) if (ReferenceEquals(owner, source)) { owner = null; sink = null; }
    }

    internal static void Request(string why)
    {
        Func<Task>? send;
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            if (sink is null || lastSent != 0 && now - lastSent < Stopwatch.Frequency / 4) return;
            lastSent = now; send = sink;
        }
        _ = send().ContinueWith(t => Program.LogError("usb", $"keyframe request ({why}) not sent: " + t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);
    }
}
