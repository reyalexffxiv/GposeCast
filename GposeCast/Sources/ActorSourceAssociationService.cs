using System;
using System.Linq;
using System.Numerics;
using GposeCast.Models;
using GposeCast.Services;

namespace GposeCast.Sources;

/// <summary>
/// Owns game-side source/provenance evidence. Provider-specific evidence remains in the provider boundary.
/// </summary>
public sealed class ActorSourceAssociationService
{
    private readonly ActorScannerService actorScanner;
    private readonly ImportProvenanceRegistry importProvenance;

    public ActorSourceAssociationService(
        ActorScannerService actorScanner,
        ImportProvenanceRegistry importProvenance)
    {
        this.actorScanner = actorScanner;
        this.importProvenance = importProvenance;
    }

    internal AppearanceSourceAssociation ResolveAppearanceSource(ActorEntry renderActor)
    {
        if (!renderActor.IsGposeActor)
        {
            return new AppearanceSourceAssociation(
                renderActor,
                renderActor,
                ImportProvenanceStatus.NotApplicable,
                "render-source",
                string.Empty);
        }

        if (!importProvenance.TryGet(renderActor, out var record))
        {
            return new AppearanceSourceAssociation(
                renderActor,
                renderActor,
                ImportProvenanceStatus.NotRecorded,
                "render-source",
                $"No GPose Cast import-source record exists for {renderActor.DisplayName} at object index {renderActor.Key.ObjectIndex}. Re-import the actor with this build first.");
        }

        var source = actorScanner.FindAnyCurrent(record.SourceKey, record.SourceName, record.SourceObjectKind);
        if (source is null || source.Address == nint.Zero)
        {
            return new AppearanceSourceAssociation(
                renderActor,
                renderActor,
                ImportProvenanceStatus.RecordedUnavailable,
                "render-source",
                $"The recorded overworld source for {renderActor.DisplayName} is no longer present in ObjectTable.");
        }

        if (!source.IsOverworldActor || !source.IsPlayerCharacter)
        {
            return new AppearanceSourceAssociation(
                renderActor,
                renderActor,
                ImportProvenanceStatus.RecordedUnavailable,
                "render-source",
                $"The recorded source resolved to object index {source.Key.ObjectIndex}, which is not an overworld player.");
        }

        return new AppearanceSourceAssociation(
            renderActor,
            source,
            ImportProvenanceStatus.RecordedResolved,
            "recorded-original-overworld-source",
            $"importedIndex={renderActor.Key.ObjectIndex} originalIndex={source.Key.ObjectIndex} originalAddress=0x{source.Address:X}");
    }

    public NativeForkAssociationEvidence ResolveNativeForkEvidence(ActorEntry gposeActor)
    {
        var candidates = actorScanner.FindExactNameOverworldPlayers(gposeActor.Name)
            .Where(candidate => candidate.IsOverworldActor &&
                                candidate.IsPlayerCharacter &&
                                candidate.Address != nint.Zero &&
                                string.Equals(candidate.Name, gposeActor.Name, StringComparison.Ordinal))
            .ToList();

        var uniqueWorldActor = candidates.Count == 1 ? candidates[0] : null;
        float? positionDistance = uniqueWorldActor is null
            ? null
            : Vector3.Distance(gposeActor.Position, uniqueWorldActor.Position);

        return new NativeForkAssociationEvidence(
            gposeActor,
            candidates,
            uniqueWorldActor,
            positionDistance);
    }
}
