using System.Text.Json.Serialization;

namespace Smoke.Assets.Staging;

/// <summary>Review workflow status for staged assets.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StagingAssetStatus>))]
public enum StagingAssetStatus
{
    PendingReview,
    Approved,
    NeedsRevision
}
