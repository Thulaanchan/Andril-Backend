using System;

namespace Andril.Hobbies.DTOs;

public sealed record MapAttractionDto(
    Guid Id,
    string Name,
    double Latitude,
    double Longitude
);

public sealed record MapContributionSubmissionRequest(
    Guid AttractionId,
    Guid CaptureSessionId,
    string StorageObjectKey,
    string Description,
    double Latitude,
    double Longitude
);

public sealed record MapContributionDto(
    Guid ContributionId,
    Guid AttractionId,
    Guid CaptureSessionId,
    string Description,
    string Status,
    DateTimeOffset SubmittedAtUtc
);
