using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Small, dependency-free reader for the shared JSON .pose format used by current GPose tools.
/// The preview currently consumes the Bones container only; weapon/prop containers can be added
/// independently later without coupling file parsing to the renderer.
/// </summary>
public sealed class PoseFileReader
{
    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.OrdinalIgnoreCase);

    public bool TryRead(string path, out PoseDocument document, out string error)
    {
        document = new PoseDocument();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "The selected pose file no longer exists.";
            return false;
        }

        try
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(path);
            if (cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == lastWriteUtc)
            {
                document = cached.Document;
                return true;
            }

            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(json.RootElement, "Bones", out var bones) ||
                bones.ValueKind != JsonValueKind.Object)
            {
                error = "This .pose file does not contain a readable Bones container.";
                return false;
            }

            var parsed = new PoseDocument();
            foreach (var bone in bones.EnumerateObject())
            {
                if (bone.Value.ValueKind != JsonValueKind.Object)
                    continue;

                Vector3? position = null;
                Quaternion? rotation = null;
                Vector3? scale = null;

                if (TryGetPropertyIgnoreCase(bone.Value, "Position", out var positionJson) &&
                    TryReadVector3(positionJson, out var parsedPosition))
                    position = parsedPosition;

                if (TryGetPropertyIgnoreCase(bone.Value, "Rotation", out var rotationJson) &&
                    TryReadQuaternion(rotationJson, out var parsedRotation))
                    rotation = NormalizeSafe(parsedRotation);

                if (TryGetPropertyIgnoreCase(bone.Value, "Scale", out var scaleJson) &&
                    TryReadVector3(scaleJson, out var parsedScale))
                    scale = parsedScale;

                if (position is null && rotation is null && scale is null)
                    continue;

                parsed.Bones[bone.Name] = new PoseBoneTransform(position, rotation, scale);
            }

            if (parsed.Bones.Count == 0)
            {
                error = "The selected .pose file contains no readable bone transforms.";
                return false;
            }

            cache[path] = new CacheEntry(lastWriteUtc, parsed);
            document = parsed;
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Gpose Cast: failed to parse pose file '{path}'.");
            error = $"Could not read {Path.GetFileName(path)} as a pose file.";
            return false;
        }
    }

    private static bool TryReadVector3(JsonElement element, out Vector3 value)
    {
        value = default;
        if (TryReadFloatComponents(element, 3, out var components))
        {
            value = new Vector3(components[0], components[1], components[2]);
            return IsFinite(value);
        }

        if (element.ValueKind == JsonValueKind.Object &&
            TryReadNamedFloat(element, "X", out var x) &&
            TryReadNamedFloat(element, "Y", out var y) &&
            TryReadNamedFloat(element, "Z", out var z))
        {
            value = new Vector3(x, y, z);
            return IsFinite(value);
        }

        return false;
    }

    private static bool TryReadQuaternion(JsonElement element, out Quaternion value)
    {
        value = default;
        if (TryReadFloatComponents(element, 4, out var components))
        {
            value = new Quaternion(components[0], components[1], components[2], components[3]);
            return IsFinite(value);
        }

        if (element.ValueKind == JsonValueKind.Object &&
            TryReadNamedFloat(element, "X", out var x) &&
            TryReadNamedFloat(element, "Y", out var y) &&
            TryReadNamedFloat(element, "Z", out var z) &&
            TryReadNamedFloat(element, "W", out var w))
        {
            value = new Quaternion(x, y, z, w);
            return IsFinite(value);
        }

        return false;
    }

    /// <summary>
    /// Supports the string representation used by Anamnesis/current pose files ("x, y, z"),
    /// plus JSON arrays for interoperability with tools that emit numeric arrays.
    /// </summary>
    private static bool TryReadFloatComponents(JsonElement element, int count, out float[] values)
    {
        values = Array.Empty<float>();

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != count)
            {
                parts = text.Split((char[]?)null, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != count)
                    return false;
            }

            values = new float[count];
            for (var i = 0; i < count; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                    !float.IsFinite(values[i]))
                    return false;
            }

            return true;
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != count)
            return false;

        values = new float[count];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (!TryReadFloat(item, out values[index++]))
                return false;
        }

        return true;
    }

    private static bool TryReadNamedFloat(JsonElement element, string name, out float value)
    {
        value = default;
        return TryGetPropertyIgnoreCase(element, name, out var property) && TryReadFloat(property, out value);
    }

    private static bool TryReadFloat(JsonElement element, out float value)
    {
        value = default;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetSingle(out value):
                return float.IsFinite(value);
            case JsonValueKind.String:
                return float.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                       float.IsFinite(value);
            default:
                return false;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
            return true;

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static Quaternion NormalizeSafe(Quaternion value)
    {
        var lengthSquared = value.LengthSquared();
        return !float.IsFinite(lengthSquared) || lengthSquared < 0.000001f
            ? Quaternion.Identity
            : Quaternion.Normalize(value);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    private sealed record CacheEntry(DateTime LastWriteUtc, PoseDocument Document);
}
