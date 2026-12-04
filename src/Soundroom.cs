using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Lumi;

/// <summary>
/// Soundroom: a shareable code with the queue and the moment it started. Everyone who joins
/// lands on the same song at the same second. No server, no account: the code is the room.
/// </summary>
internal static class Soundroom
{
    private const string Prefix = "lumi-room:";

    public sealed record Room(string[] Ids, double[] Durations, long StartUnixMs)
    {
        /// <summary>Which song and how many seconds into it the room is right now (-1 when it is over).</summary>
        public (int Index, double Offset) Position(DateTimeOffset now)
        {
            var elapsed = (now.ToUnixTimeMilliseconds() - StartUnixMs) / 1000.0;
            if (elapsed < 0) elapsed = 0;
            for (var i = 0; i < Durations.Length; i++)
            {
                if (elapsed < Durations[i] - 2) return (i, elapsed);
                elapsed -= Durations[i];
            }
            return (-1, 0);
        }
    }

    public static string Create(IReadOnlyList<Track> tracks, double positionSeconds)
    {
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (long)(positionSeconds * 1000);
        var songs = string.Join(",", tracks.Select(track =>
            $"{track.VideoId}:{(int)Math.Round(track.DurationSeconds > 0 ? track.DurationSeconds : 210)}"));
        var payload = $"1|{start.ToString(CultureInfo.InvariantCulture)}|{songs}";
        return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool TryParse(string text, out Room? room)
    {
        room = null;
        var at = text.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        try
        {
            var token = new string(text[(at + Prefix.Length)..].TakeWhile(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
            var base64 = token.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(base64)).Split('|');
            if (parts.Length != 3 || parts[0] != "1") return false;
            var start = long.Parse(parts[1], CultureInfo.InvariantCulture);
            var songs = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(song => song.Split(':'))
                .Where(pair => pair.Length == 2 && YouTube.IsVideoId(pair[0]) && double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                .ToList();
            if (songs.Count == 0) return false;
            room = new Room(
                songs.Select(pair => pair[0]).ToArray(),
                songs.Select(pair => double.Parse(pair[1], CultureInfo.InvariantCulture)).ToArray(),
                start);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
