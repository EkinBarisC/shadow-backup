namespace Vss.Net;

/// <summary>The shadow copy of one volume in a <see cref="VssSnapshotSet"/>.</summary>
/// <param name="Id">The VSS ID of this shadow copy.</param>
/// <param name="VolumeName">The original volume, as a volume GUID path such as <c>\\?\Volume{…}\</c>.</param>
/// <param name="DeviceObject">The shadow copy device, such as <c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7</c>; files are read below it.</param>
/// <param name="CreatedAt">When VSS took the shadow copy.</param>
public sealed record VssSnapshot(Guid Id, string VolumeName, string DeviceObject, DateTimeOffset CreatedAt);

/// <summary>A set recorded by a requester with the same name that still exists but is not held by this requester.</summary>
/// <param name="Id">The snapshot set ID.</param>
/// <param name="VolumeNames">The original volumes of its shadow copies, as volume GUID paths.</param>
/// <param name="CreatedAt">When VSS took the shadow copies.</param>
public sealed record VssOrphanedSet(Guid Id, IReadOnlyList<string> VolumeNames, DateTimeOffset CreatedAt);
