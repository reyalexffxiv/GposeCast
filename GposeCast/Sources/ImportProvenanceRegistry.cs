using System.Collections.Generic;
using Dalamud.Game.ClientState.Objects.Enums;
using GposeCast.Models;

namespace GposeCast.Sources;

/// <summary>
/// Records where GPose Cast imported actors came from for the current GPose session.
/// </summary>
public sealed class ImportProvenanceRegistry
{
    private readonly Dictionary<ActorKey, ImportProvenanceRecord> records = new();

    internal void Record(ActorEntry importedActor, ActorEntry sourceActor)
        => records[importedActor.Key] = new ImportProvenanceRecord(
            sourceActor.Key,
            sourceActor.Name,
            sourceActor.ObjectKind);

    internal bool TryGet(ActorEntry importedActor, out ImportProvenanceRecord record)
        => records.TryGetValue(importedActor.Key, out record);

    internal int ClearSession()
    {
        var count = records.Count;
        records.Clear();
        return count;
    }
}

internal readonly record struct ImportProvenanceRecord(
    ActorKey SourceKey,
    string SourceName,
    ObjectKind SourceObjectKind);
