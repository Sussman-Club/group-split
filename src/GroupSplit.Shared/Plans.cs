using System.Text.Json.Serialization;

namespace GroupSplit.Shared;

/// <summary>What an account may use. Stored and sent by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlanKind>))]
public enum PlanKind
{
    /// <summary>Groups, expenses, balances, settlements, invitations and the MCP connector.</summary>
    Free,

    /// <summary>Free, plus bank sync and receipt reading: the two things that cost the most to run.</summary>
    Connected
}

/// <summary>The plan an account is on right now.</summary>
/// <param name="Complimentary">
/// True when staff gave the plan and nobody pays for it. Every Connected plan is one until
/// payments exist (#588).
/// </param>
/// <param name="EndsAt">When a complimentary plan stops; null when it does not.</param>
public sealed record PlanInfo(PlanKind Kind, bool Complimentary = false, DateTimeOffset? EndsAt = null);

/// <summary>A complimentary Connected plan given by staff.</summary>
/// <param name="Until">When it ends; null to keep it until it is revoked.</param>
/// <param name="Reason">Why, in a few words: "family", "beta tester".</param>
public sealed record GrantPlanRequest(DateTimeOffset? Until, string Reason);
