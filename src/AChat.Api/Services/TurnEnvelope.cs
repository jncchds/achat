using System.Text.Json;
using Allm.Output;

namespace AChat.Api.Services;

/// <summary>
/// The structured turn envelope (§4.7): every chat turn returns one JSON object,
/// <c>{"reply": "...", "mood": ...}</c> (more fields arrive in later steps).
/// <c>reply</c> is the only field the user sees and always comes first so it can
/// be streamed.
/// </summary>
/// <param name="Reply">What the user sees. Never null — falls back to the raw text.</param>
/// <param name="MoodSet">The envelope carried a string <c>mood</c> field
/// (an empty string means "clear the mood"; null / absent means unchanged).</param>
/// <param name="Mood">New mood text when <paramref name="MoodSet"/>.</param>
/// <param name="Valid">The whole object parsed. When false no side effects are applied.</param>
/// <param name="Memories">Things the bot asked to remember (§4.7); null when none. Not yet capped.</param>
/// <param name="Traits">Trait changes the bot asked for (§4.7); null when none. Guardrails apply later.</param>
public sealed record TurnEnvelope(string Reply, bool MoodSet, string? Mood, bool Valid,
    IReadOnlyList<MemoryCandidate>? Memories = null,
    TraitChanges? Traits = null)
{
    public const int MaxMoodLength = 120;

    /// <summary>
    /// Tolerant parse of the model's final text (§4.7): Allm finds the JSON (code fence,
    /// prose around it, trailing commas). On any failure the turn is not lost — the reply recovered
    /// by the streaming reader (or the raw text) is shown and no side effects apply.
    /// </summary>
    public static TurnEnvelope Parse(string raw, string? streamedReply = null)
    {
        if (JsonExtract.TryParse(raw, out var doc))
        {
            using var _ = doc;
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("reply", out var r)
                && r.ValueKind == JsonValueKind.String)
            {
                var moodSet = false;
                string? mood = null;
                if (doc.RootElement.TryGetProperty("mood", out var m) && m.ValueKind == JsonValueKind.String)
                {
                    moodSet = true;
                    mood = m.GetString()!.Trim();
                    if (mood.Length > MaxMoodLength) mood = mood[..MaxMoodLength].TrimEnd();
                }
                return new TurnEnvelope(r.GetString()!.Trim(), moodSet, mood, true,
                    ParseMemories(doc.RootElement), ParseTraits(doc.RootElement));
            }
        }

        var recovered = !string.IsNullOrWhiteSpace(streamedReply) ? streamedReply!.Trim() : raw.Trim();
        return new TurnEnvelope(recovered, false, null, false);
    }

    /// <summary>Lenient: skips malformed elements, clamps importance, defaults the kind to Fact.</summary>
    private static List<MemoryCandidate>? ParseMemories(JsonElement root)
    {
        if (!root.TryGetProperty("memories", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var result = new List<MemoryCandidate>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!el.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.String) continue;
            var content = c.GetString()?.Trim();
            if (string.IsNullOrEmpty(content)) continue;

            var kind = AChat.Core.Models.MemoryKind.Fact;
            if (el.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String)
                Enum.TryParse(k.GetString(), ignoreCase: true, out kind);

            var importance = 3;
            if (el.TryGetProperty("importance", out var imp) && imp.TryGetInt32(out var v))
                importance = Math.Clamp(v, 1, 5);

            result.Add(new MemoryCandidate(content, kind, importance));
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>Lenient: strings trimmed, empty / duplicate ones skipped; non-integer ids skipped.</summary>
    private static TraitChanges? ParseTraits(JsonElement root)
    {
        if (!root.TryGetProperty("traits", out var t) || t.ValueKind != JsonValueKind.Object) return null;
        var add = new List<string>();
        if (t.TryGetProperty("add", out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var el in a.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String) continue;
                var text = el.GetString()?.Trim();
                if (string.IsNullOrEmpty(text) || add.Contains(text, StringComparer.OrdinalIgnoreCase)) continue;
                add.Add(text);
            }
        var retire = new List<int>();
        if (t.TryGetProperty("retire", out var r) && r.ValueKind == JsonValueKind.Array)
            foreach (var el in r.EnumerateArray())
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var id) && !retire.Contains(id))
                    retire.Add(id);
        return add.Count + retire.Count > 0 ? new TraitChanges(add, retire) : null;
    }
}
