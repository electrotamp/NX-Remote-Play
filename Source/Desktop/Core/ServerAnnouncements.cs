using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NxRemotePlay.Client.Core;

// The messages the rendezvous server announces to this app ("ANNOUNCE windows" over TCP, once a minute), shown in the
// scrolling banner. Nothing is shown while the server announces nothing, cannot be reached, or is too old to know the
// command. Same request and reply as the Android and Switch apps; see COMPATIBILITY.md "Announcements".
internal static class ServerAnnouncements
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(60), Timeout = TimeSpan.FromSeconds(3);

    // The banner's text: the announcements joined by a separator, or "" for none.
    public static volatile string Text = "";

    public static void Start(CancellationToken lifetime) => Task.Run(async () =>
    {
        int failures = 0;
        while (!lifetime.IsCancellationRequested)
        {
            var reply = await Ask(lifetime);
            if (reply is not null) { failures = 0; Text = Parse(reply); }
            else if (++failures >= 2) Text = "";   // one lost request does not make the banner blink
            try { await Task.Delay(Interval, lifetime); } catch (OperationCanceledException) { return; }
        }
    });

    // "OK" -> none; "OK a\tb" -> "a • b" (each text's colour ends before the separator). Anything else (ERR BADCMD from
    // an older server) -> none.
    public static string Parse(string reply) =>
        reply.StartsWith("OK ", StringComparison.Ordinal)
            ? string.Join("{/}   •   ", reply[3..].Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : "";

    // Colour marks: {red} {green} {yellow} {orange} {blue} {white} or {#RRGGBB} start a colour, {/} returns to the
    // normal one; other text in braces is shown as written. Same marks and colours in every app (COMPATIBILITY.md K15).
    public static List<(string Text, uint? Rgb)> Segments(string text)
    {
        var parts = new List<(string, uint?)>();
        var run = new StringBuilder();
        uint? rgb = null;
        for (int i = 0; i < text.Length;)
        {
            int close = text[i] == '{' ? text.IndexOf('}', i) : -1;
            if (close > i && TryColor(text[(i + 1)..close], out var next))
            {
                if (run.Length > 0) { parts.Add((run.ToString(), rgb)); run.Clear(); }
                rgb = next;
                i = close + 1;
            }
            else run.Append(text[i++]);
        }
        if (run.Length > 0) parts.Add((run.ToString(), rgb));
        return parts;
    }

    static bool TryColor(string name, out uint? rgb)
    {
        rgb = name.ToLowerInvariant() switch
        {
            "red" => 0xFF5A61, "green" => 0x40E073, "yellow" => 0xFFDB4D, "orange" => 0xFF9E38, "blue" => 0x6BC2FF, "white" => 0xFFFFFF,
            _ => null,
        };
        if (rgb is not null || name == "/") return true;
        if (name.Length == 7 && name[0] == '#' && uint.TryParse(name[1..], System.Globalization.NumberStyles.HexNumber, null, out uint hex)) { rgb = hex; return true; }
        return false;
    }

    static async Task<string?> Ask(CancellationToken lifetime)
    {
        if (!ServerAddress.TryParse(ServerAddress.Effective(Program.Options), out var host, out int port)) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(Timeout);
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(host, port, timeout.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("ANNOUNCE windows" + UpdateCheck.RendezvousTag + "\n"), timeout.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);   // one line, any length
            return await reader.ReadLineAsync(timeout.Token);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException) { return null; }
    }
}
