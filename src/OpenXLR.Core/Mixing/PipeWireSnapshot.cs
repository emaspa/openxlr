using System;
using System.Collections.Generic;
using System.Text.Json;

#if OPENXLR_UI
namespace OpenXLR.UI;
#else
namespace OpenXLR.Core.Mixing;
#endif

/// <summary>
/// pw-dump may append change arrays while the graph is changing. Fold those
/// batches by registry id, replacing full objects and removing tombstones.
/// </summary>
internal static class PipeWireSnapshot
{
    internal static JsonDocument Parse(ReadOnlySpan<byte> json)
    {
        try { return ParseBatches(json); }
        catch (JsonException) when (KeyUnnamedMembers(json) is { } keyed) { return ParseBatches(keyed); }
    }

    /// <summary>One array of a pw-dump subscription, keyed as <see cref="KeyUnnamedMembers"/> keys it when it does not parse as written.</summary>
    internal static JsonDocument ParseBatch(ReadOnlyMemory<byte> json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException) when (KeyUnnamedMembers(json.Span) is { } keyed) { return JsonDocument.Parse(keyed); }
    }

    /// <summary>
    /// pw-dump writes each param of an object under the param's name, and a
    /// param its own PipeWire has no name for with no key at all, which is
    /// not JSON. A pw-dump older than the PipeWire it talks to does that for
    /// every param the newer PipeWire added, such as Capability and
    /// PeerCapability on the ports of a 1.6 server read by a 1.4 pw-dump.
    /// Gives each such member the key "unnamed-N", unique in the document,
    /// and returns null when every member has a key.
    /// </summary>
    internal static byte[]? KeyUnnamedMembers(ReadOnlySpan<byte> json)
    {
        var output = new List<byte>(json.Length + 64);
        var objects = new Stack<bool>();
        bool quoted = false, escaped = false, wantKey = false;
        int added = 0;
        foreach (byte b in json)
        {
            if (quoted)
            {
                if (escaped) escaped = false;
                else if (b == '\\') escaped = true;
                else if (b == '"') quoted = false;
                output.Add(b);
                continue;
            }
            if (wantKey && b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                wantKey = false;
                if (b is not ((byte)'"' or (byte)'}'))
                    output.AddRange(System.Text.Encoding.ASCII.GetBytes($"\"unnamed-{++added}\": "));
            }
            switch (b)
            {
                case (byte)'"': quoted = true; break;
                case (byte)'{': objects.Push(true); wantKey = true; break;
                case (byte)'[': objects.Push(false); break;
                case (byte)'}' or (byte)']': if (objects.Count > 0) objects.Pop(); break;
                case (byte)',': wantKey = objects.Count > 0 && objects.Peek(); break;
            }
            output.Add(b);
        }
        return added == 0 ? null : output.ToArray();
    }

    private static JsonDocument ParseBatches(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json,
            new JsonReaderOptions { AllowMultipleValues = true });
        JsonDocument first = JsonDocument.ParseValue(ref reader);
        bool returnedFirst = false;
        try
        {
            if (first.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected a PipeWire object array.");
            // Most snapshots contain one array. Keep that document without
            // cloning and serializing the entire graph on every sweep.
            if (!reader.Read())
            {
                returnedFirst = true;
                return first;
            }

            var objects = new Dictionary<uint, JsonElement>();
            Apply(first.RootElement, objects);
            do
            {
                using JsonDocument batch = JsonDocument.ParseValue(ref reader);
                Apply(batch.RootElement, objects);
            } while (reader.Read());
            return JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(objects.Values));
        }
        finally
        {
            if (!returnedFirst) first.Dispose();
        }
    }

    private static void Apply(JsonElement batch, Dictionary<uint, JsonElement> objects)
    {
        if (batch.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected a PipeWire object array.");
        foreach (JsonElement item in batch.EnumerateArray())
        {
            uint id = RegistryId(item);
            if (IsRemoval(item))
                objects.Remove(id);
            else
                objects[id] = item.Clone();
        }
    }

    internal static uint RegistryId(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out JsonElement key)
            || key.ValueKind != JsonValueKind.Number || !key.TryGetUInt32(out uint id))
            throw new JsonException("PipeWire update has no valid registry id.");
        return id;
    }

    internal static bool IsRemoval(JsonElement item)
        => item.TryGetProperty("info", out JsonElement info) && info.ValueKind == JsonValueKind.Null
            || item.TryGetProperty("props", out JsonElement props) && props.ValueKind == JsonValueKind.Null;
}
