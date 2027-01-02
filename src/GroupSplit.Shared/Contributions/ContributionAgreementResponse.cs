namespace GroupSplit.Shared;

/// <summary>A contribution agreement as its group sees it, with where the current month stands.</summary>
/// <param name="Details">What it says, ready to send back changed.</param>
/// <param name="SpentThisMonth">The eligible spending so far this month, or zero when it does not cover this month.</param>
/// <param name="CoveredThisMonth">
/// How much of <paramref name="SpentThisMonth"/> the contributor's money covers: the smaller of
/// the two amounts.
/// </param>
public sealed record ContributionAgreementResponse(
    Guid Id,
    ContributionAgreementRequest Details,
    string ContributorName,
    IReadOnlyList<ContributionAgreementName> Categories,
    IReadOnlyList<ContributionAgreementName> Participants,
    decimal SpentThisMonth,
    decimal CoveredThisMonth);

/// <summary>A category or a person an agreement names, with what to call them.</summary>
public sealed record ContributionAgreementName(Guid Id, string Name);
