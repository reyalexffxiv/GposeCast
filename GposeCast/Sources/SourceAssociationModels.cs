using System.Collections.Generic;
using GposeCast.Models;

namespace GposeCast.Sources;

internal enum ImportProvenanceStatus
{
    NotApplicable,
    NotRecorded,
    RecordedResolved,
    RecordedUnavailable,
}

internal readonly record struct AppearanceSourceAssociation(
    ActorEntry RenderActor,
    ActorEntry AppearanceSource,
    ImportProvenanceStatus ProvenanceStatus,
    string Resolution,
    string Detail);

public readonly record struct NativeForkAssociationEvidence(
    ActorEntry GposeActor,
    IReadOnlyList<ActorEntry> ExactNameOverworldCandidates,
    ActorEntry? UniqueWorldActor,
    float? PositionDistance)
{
    public int ExactNameOverworldCandidateCount => ExactNameOverworldCandidates.Count;
}

internal readonly record struct ProviderAssociationEvidence(
    bool ExactAddressMatched,
    bool NameOnlyFallback,
    bool ConflictingNonzeroAddress,
    int ExactAddressCandidateCount,
    int PossibleNameCandidateCount,
    int ConflictingNameCandidateCount,
    int CandidatesExamined,
    bool EnumerationCompleted,
    bool EnumerationTruncated,
    bool EnumerationFailed,
    string EnumerationFailureType,
    nint PairAddress,
    nint HandlerAddress);
