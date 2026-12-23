using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TacticalRmmMcp.Modules.TacticalRmm.RawApi;

/// <summary>Masks values of secret-like properties at any depth.</summary>
internal static class ApiRedactor {
    internal const string Mask = "[redacted]";

    private static readonly string[] SecretWords = [
        "password", "passwd", "passphrase", "secret", "token", "apikey", "privatekey", "connectionstring",
        "credential", "accesskey", "signingkey", "encryptionkey", "sharedkey"
    ];

    // URL actions keep webhook credentials (e.g. an Authorization header) inside these free-text fields.
    private static readonly string[] SecretFields = ["rest_headers", "rest_body"];

    internal static bool IsSecretName(string name) {
        var compact = new string([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        return SecretWords.Any(w => compact.Contains(w, StringComparison.Ordinal))
            || SecretFields.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Masks in place and returns how many values were masked. Nulls, booleans and empty strings are kept.</summary>
    internal static int Redact(JsonNode? node) {
        switch (node) {
            case JsonObject obj:
                var count = RedactNamedValues(obj);
                foreach (var (key, value) in obj.ToList()) {
                    if (IsSecretName(key) && HasSecret(value)) {
                        obj[key] = Mask;
                        count++;
                    } else if (MaskUrlSecrets(value) is { } masked) {
                        obj[key] = masked;
                        count++;
                    } else {
                        count += Redact(value);
                    }
                }
                return count;
            case JsonArray array:
                var masks = 0;
                for (var i = 0; i < array.Count; i++) {
                    if (MaskUrlSecrets(array[i]) is { } masked) {
                        array[i] = masked;
                        masks++;
                    } else {
                        masks += Redact(array[i]);
                    }
                }
                return masks;
            default:
                return 0;
        }
    }

    // Key store entries, custom fields and registry values carry the secret's name in a sibling property.
    private static int RedactNamedValues(JsonObject obj) {
        var count = 0;
        if (Text(obj, "name") is { } name && IsSecretName(name)) {
            count += MaskProperty(obj, "value") + MaskProperty(obj, "data");
        }
        if (Text(obj, "object_type") is { } type && KeyStoreTypes.Contains(type, StringComparer.OrdinalIgnoreCase)) {
            count += AuditSnapshots.Sum(key => obj[key] is JsonObject snapshot ? MaskProperty(snapshot, "value") : 0);
        }
        return count;
    }

    private static readonly string[] KeyStoreTypes = ["keystore", "globalkvstore"];
    private static readonly string[] AuditSnapshots = ["before_value", "after_value"];

    private static string? Text(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int MaskProperty(JsonObject obj, string key) {
        if (!HasSecret(obj[key])) {
            return 0;
        }
        obj[key] = Mask;
        return 1;
    }

    /// <summary>
    /// Masks only by property name and returns the masked names, so a person approving the body sees every other value exactly as sent.
    /// </summary>
    internal static List<string> RedactForApproval(JsonNode? node) {
        var names = new List<string>();
        switch (node) {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToList()) {
                    if (IsSecretName(key) && HasSecret(value)) {
                        obj[key] = Mask;
                        names.Add(key);
                    } else {
                        names.AddRange(RedactForApproval(value));
                    }
                }
                break;
            case JsonArray array:
                names.AddRange(array.SelectMany(RedactForApproval));
                break;
        }
        return names;
    }

    // MeshCentral control/terminal/file links carry a login token that opens a remote session.
    private static readonly Regex UrlSecret = new(
        @"(?<=[?&](?:login|token|auth|key|apikey|access_token|code)=)[^&#\s""]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex AssignedSecret = new(
        @"^(?<name>[A-Za-z_][A-Za-z0-9_]*)=.+$", RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Masks secrets inside string values: login tokens in URLs, NAME=value items (script env_vars and args) whose
    /// name is secret-like, and JSON documents stored as text.
    /// </summary>
    private static string? MaskUrlSecrets(JsonNode? value) {
        if (value is null || value.GetValueKind() != JsonValueKind.String) {
            return null;
        }
        var text = value.GetValue<string>();
        if (AssignedSecret.Match(text) is { Success: true } assigned && IsSecretName(assigned.Groups["name"].Value)) {
            return assigned.Groups["name"].Value + "=" + Mask;
        }
        if (text.TrimStart() is ['{' or '[', ..] && TryParse(text) is { } embedded && Redact(embedded) > 0) {
            return embedded.ToJsonString();
        }
        var masked = UrlSecret.Replace(text, Mask);
        return masked == text ? null : masked;
    }

    private static JsonNode? TryParse(string text) {
        try {
            return JsonNode.Parse(text);
        } catch (JsonException) {
            return null;
        }
    }

    private static bool HasSecret(JsonNode? value) =>
        value is not null && value.GetValueKind() switch {
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            _ => true
        };
}

/// <summary>Renders tool output and trims it to stay under a character budget.</summary>
internal static class ApiOutputLimiter {
    internal const int MaxChars = 150_000;
    internal const int NoticeReserve = 1_000;
    internal const int RenderChars = MaxChars - NoticeReserve;
    private const int MaxStringChars = 2_000;
    private const int MaxJsonStarts = 8;
    private const int MinJsonChars = 200;

    private static readonly System.Text.Encodings.Web.JavaScriptEncoder RelaxedEncoder =
        System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = RelaxedEncoder };

    private static readonly Regex ShownOfTotal = new(
        @"Showing \d+ of (?<total>\d+) records", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static string Render(JsonObject envelope, string dataKey, int? maxChars = null) =>
        RenderAs(envelope, dataKey, maxChars ?? RenderChars, maxChars ?? MaxChars);

    /// <summary>Compact JSON with each record of <paramref name="dataKey"/> on its own line.</summary>
    internal static string Serialize(JsonObject envelope, string dataKey) {
        if (envelope[dataKey] is not JsonArray { Count: > 0 }) {
            return envelope.ToJsonString(Compact);
        }
        var text = new StringBuilder("{");
        foreach (var (key, value) in envelope) {
            if (text.Length > 1) {
                text.Append(',');
            }
            text.Append(JsonSerializer.Serialize(key, Compact)).Append(':');
            text.Append(key == dataKey && value is JsonArray rows ? SerializeRows(rows) : value?.ToJsonString(Compact) ?? "null");
        }
        return text.Append('}').ToString();
    }

    private static string SerializeRows(JsonArray rows) =>
        rows.Count == 0 ? "[]" : "[\n" + string.Join(",\n", rows.Select(r => r?.ToJsonString(Compact) ?? "null")) + "\n]";

    private static string RenderAs(JsonObject envelope, string dataKey, int maxChars, int limit) {
        ArgumentNullException.ThrowIfNull(envelope);
        var text = Serialize(envelope, dataKey);
        if (text.Length <= maxChars) {
            return text;
        }

        if (Records(envelope[dataKey]) is { Count: > 1 } records) {
            var total = PriorTotal(envelope["truncated"]) ?? records.Count;
            while (text.Length > maxChars && records.Count > 1) {
                RemoveTail(records, Keep(records.Count, text.Length, maxChars));
                envelope["truncated"] = string.Create(CultureInfo.InvariantCulture,
                    $"Showing {records.Count} of {total} records to stay under {limit} characters. Ask for a smaller page or narrower filters.");
                text = Serialize(envelope, dataKey);
            }
            if (text.Length <= maxChars) {
                return text;
            }
        }

        if (TrimStrings(envelope[dataKey]) > 0) {
            envelope["truncated"] = $"Long text values were cut to {MaxStringChars} characters. {envelope["truncated"]?.GetValue<string>()}".Trim();
            text = Serialize(envelope, dataKey);
            if (text.Length <= maxChars) {
                return text;
            }
        }

        var data = envelope[dataKey]?.ToJsonString() ?? "";
        envelope[dataKey] = data[..Math.Min(data.Length, maxChars / 2)];
        envelope["truncated"] = string.Create(CultureInfo.InvariantCulture,
            $"The response was {data.Length} characters, too large to show whole; data holds the start of it as text. Narrow the request.");
        return Serialize(envelope, dataKey);
    }

    /// <summary>Trims any tool text to <paramref name="maxChars"/>: a JSON object by records like <see cref="Render"/>, other text by cutting it with a note.</summary>
    internal static string LimitText(string text, int maxChars = MaxChars) {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maxChars) {
            return text;
        }
        if (FindJson(text) is { } part && maxChars - part.Prefix.Length - part.Suffix.Length is var budget and >= MinJsonChars) {
            var json = part.Node switch {
                JsonObject envelope => LimitObject(envelope, budget, maxChars),
                JsonArray items => LimitArray(items, budget, maxChars),
                _ => null
            };
            if (json is not null && json.Length <= budget) {
                return part.Prefix + json + part.Suffix;
            }
        }
        return Cut(text, maxChars);
    }

    private static string? LimitObject(JsonObject envelope, int budget, int limit) {
        if (envelope.Count == 0) {
            return null;
        }
        var dataKey = envelope.MaxBy(p => p.Value?.ToJsonString().Length ?? 0).Key;
        return RenderAs(envelope, dataKey, budget, limit);
    }

    private static string? LimitArray(JsonArray items, int budget, int limit) {
        var total = items.Count;
        string Note(string extra) => string.Create(CultureInfo.InvariantCulture,
            $"\n\n[truncated: showing {items.Count} of {total} items to stay under {limit} characters.{extra} Ask for fewer rows or narrower filters.]");
        var text = SerializeRows(items);
        while (items.Count > 1 && text.Length + Note("").Length > budget) {
            RemoveTail(items, Keep(items.Count, text.Length + Note("").Length, budget));
            text = SerializeRows(items);
        }
        if (text.Length + Note("").Length <= budget) {
            return text + Note("");
        }
        if (TrimStrings(items) > 0) {
            var note = Note(string.Create(CultureInfo.InvariantCulture, $" Long text values were cut to {MaxStringChars} characters."));
            text = SerializeRows(items);
            if (text.Length + note.Length <= budget) {
                return text + note;
            }
        }
        return null;
    }

    private static string Cut(string text, int maxChars) {
        var note = string.Create(CultureInfo.InvariantCulture,
            $"\n\n[truncated: the result was {text.Length} characters, more than the {maxChars} a tool result may hold. Narrow the request.]");
        if (note.Length >= maxChars) {
            note = "";
        }
        var keep = maxChars - note.Length;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1])) {
            keep--;
        }
        return text[..keep] + note;
    }

    private sealed record JsonPart(string Prefix, string Json, JsonNode Node, string Suffix);

    private static JsonPart? FindJson(string text) =>
        JsonStarts(text).Take(MaxJsonStarts).Select(start => ReadJson(text, start)).FirstOrDefault(part => part is not null);

    private static IEnumerable<int> JsonStarts(string text) {
        var first = text.Length - text.AsSpan().TrimStart().Length;
        if (first < text.Length && text[first] is '{' or '[') {
            yield return first;
        }
        for (var i = text.IndexOf('\n', first); i >= 0 && i + 1 < text.Length; i = text.IndexOf('\n', i + 1)) {
            if (text[i + 1] is '{' or '[') {
                yield return i + 1;
            }
        }
    }

    private static JsonPart? ReadJson(string text, int start) {
        var bytes = Encoding.UTF8.GetBytes(text[start..]);
        try {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowMultipleValues = true });
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) {
                return null;
            }
            reader.Skip();
            var length = (int)reader.BytesConsumed;
            var end = start + Encoding.UTF8.GetCharCount(bytes, 0, length);
            var node = JsonNode.Parse(bytes.AsSpan(0, length));
            return node is null ? null : new JsonPart(text[..start], text[start..end], node, text[end..]);
        } catch (JsonException) {
            return null;
        }
    }

    private static int Keep(int count, int length, int maxChars) =>
        Math.Max(1, (int)(count * ((double)maxChars / length) * 0.9));

    private static void RemoveTail(JsonArray items, int keep) {
        while (items.Count > keep) {
            items.RemoveAt(items.Count - 1);
        }
    }

    private static int? PriorTotal(JsonNode? note) =>
        note is JsonValue value && value.GetValueKind() == JsonValueKind.String
            && ShownOfTotal.Match(value.GetValue<string>()) is { Success: true } match
            && int.TryParse(match.Groups["total"].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            ? total
            : null;

    private static JsonArray? Records(JsonNode? data) =>
        data switch {
            JsonArray array => array,
            JsonObject obj => obj.Select(p => p.Value).OfType<JsonArray>().OrderByDescending(a => a.Count).FirstOrDefault(),
            _ => null
        };

    private static int TrimStrings(JsonNode? node) {
        switch (node) {
            case JsonObject obj:
                var trimmed = 0;
                foreach (var (key, value) in obj.ToList()) {
                    if (LongString(value) is { } text) {
                        obj[key] = text[..MaxStringChars] + "… [cut]";
                        trimmed++;
                    } else {
                        trimmed += TrimStrings(value);
                    }
                }
                return trimmed;
            case JsonArray array:
                var count = 0;
                for (var i = 0; i < array.Count; i++) {
                    if (LongString(array[i]) is { } text) {
                        array[i] = text[..MaxStringChars] + "… [cut]";
                        count++;
                    } else {
                        count += TrimStrings(array[i]);
                    }
                }
                return count;
            default:
                return 0;
        }
    }

    private static string? LongString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > MaxStringChars } text
            ? text
            : null;
}
