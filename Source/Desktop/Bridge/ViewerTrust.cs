using NxRemotePlay.Client.Platform;
using System;
using System.Collections.Generic;

namespace NxRemotePlay.Client.Bridge;

// What the person at this desktop chose on its Viewers list, kept in the settings file in the console's own formats:
// Options.ViewerPermissions holds "<key>\t<controls 0/1>\t<home 0/1>" lines (net/viewer_permissions.h; key = "id:<device key ID>"
// or "name:<name>", only lines with something turned off), Options.TrustedViewers holds "<device key ID>\t<name>" lines
// (net/device_key.h). Only a viewer that proved its device key can be trusted.
internal static class ViewerTrust
{
    internal const int MaxPermissions = 32, MaxTrusted = 16;
    static readonly object gate = new();

    internal static string KeyFor(string keyId, string name) => keyId.Length > 0 ? "id:" + keyId : name.Length > 0 ? "name:" + name : "";

    static List<string[]> Lines(string text, int fields)
    {
        var list = new List<string[]>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.Split('\t') is { } parts && parts.Length == fields && parts[0].Length > 0) list.Add(parts);
        return list;
    }

    static string Join(List<string[]> lines)
    {
        var text = new System.Text.StringBuilder();
        foreach (var parts in lines) text.Append(string.Join('\t', parts)).Append('\n');
        return text.ToString();
    }

    // False in self-tests, so they never write the user's settings file.
    internal static bool Persist = true;
    static void Save()
    {
        if (!Persist) return;
        try { SystemUtil.StoreSettingsString(Program.Options.SerializeToJson()); } catch (Exception) { }
    }

    // The remembered choice for this key, or null when nothing is turned off for it.
    internal static (bool Controls, bool Home)? Remembered(string key)
    {
        if (key.Length == 0) return null;
        lock (gate)
            foreach (var parts in Lines(Program.Options.ViewerPermissions, 3))
                if (parts[0] == key) return (parts[1] == "1", parts[2] == "1");
        return null;
    }

    internal static void Remember(string key, bool controls, bool home)
    {
        if (key.Length == 0) return;
        lock (gate)
        {
            var lines = Lines(Program.Options.ViewerPermissions, 3);
            lines.RemoveAll(parts => parts[0] == key);
            if (!controls || !home) lines.Add(new[] { key, controls ? "1" : "0", home ? "1" : "0" });
            while (lines.Count > MaxPermissions) lines.RemoveAt(0);
            Program.Options.ViewerPermissions = Join(lines);
        }
        Save();
    }

    internal static void Forget(string key)
    {
        lock (gate)
        {
            var lines = Lines(Program.Options.ViewerPermissions, 3);
            if (lines.RemoveAll(parts => parts[0] == key) == 0) return;
            Program.Options.ViewerPermissions = Join(lines);
        }
        Save();
    }

    internal static bool IsTrusted(string keyId)
    {
        if (keyId.Length == 0) return false;
        lock (gate)
            foreach (var parts in Lines(Program.Options.TrustedViewers, 2))
                if (parts[0] == keyId) return true;
        return false;
    }

    internal static void SetTrusted(string keyId, string name, bool on)
    {
        if (keyId.Length == 0) return;
        lock (gate)
        {
            var lines = Lines(Program.Options.TrustedViewers, 2);
            lines.RemoveAll(parts => parts[0] == keyId);
            if (on) lines.Add(new[] { keyId, name.Replace('\t', ' ').Replace('\n', ' ') });
            while (lines.Count > MaxTrusted) lines.RemoveAt(0);
            Program.Options.TrustedViewers = Join(lines);
        }
        Save();
    }

    // The name a trusted device last joined with, kept in its place in the list; nothing for an untrusted key or an empty name.
    internal static void Rename(string keyId, string name)
    {
        if (keyId.Length == 0 || name.Length == 0) return;
        name = name.Replace('\t', ' ').Replace('\n', ' ');
        lock (gate)
        {
            var lines = Lines(Program.Options.TrustedViewers, 2);
            var entry = lines.Find(parts => parts[0] == keyId);
            if (entry is null || entry[1] == name) return;
            entry[1] = name;
            Program.Options.TrustedViewers = Join(lines);
        }
        Save();
    }

    internal static List<(string KeyId, string Name)> Trusted()
    {
        var list = new List<(string, string)>();
        lock (gate) foreach (var parts in Lines(Program.Options.TrustedViewers, 2)) list.Add((parts[0], parts[1]));
        return list;
    }
}
