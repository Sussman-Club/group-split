using GroupSplit.Shared;

namespace GroupSplit.Data.Entities;

/// <summary>
/// People who share costs, and everything they share them by.
/// </summary>
/// <remarks>
/// The unit every balance is computed within. Nothing crosses a group: a rule, a category
/// and a transaction all belong to one, and "what do I owe overall" is a sum across groups
/// rather than anything a group knows about.
/// <para>
/// A person's own spending is a group too: every account has a personal group whose id is
/// the account's id, with its owner as its only member. It is a group of one, so nothing
/// that needs a second person applies to it (see <see cref="Extensions.PersonalGroupExtensions"/>).
/// </para>
/// </remarks>
public class Group : Entity
{
    /// <summary>
    /// Who is in it now. A guest is not here -- they are in <see cref="Guests"/>, a
    /// participant in the group's money without being a member of it.
    /// </summary>
    public virtual ICollection<User> Users { get; } = [];

    /// <summary>The divisions this group keeps, for its categories to point at.</summary>
    public virtual ICollection<SplitRule> SplitRules { get; } = [];

    /// <summary>What it files its spending under.</summary>
    public virtual ICollection<Category> Categories { get; } = [];

    /// <summary>The labels its expenses can carry beside their category.</summary>
    public virtual ICollection<Tag> Tags { get; } = [];

    /// <summary>The rule used when a new expense names neither a category nor a rule.</summary>
    public virtual SplitRule? DefaultSplitRule { get; set; }

    /// <summary>The id of <see cref="DefaultSplitRule"/>, exposed for group settings writes.</summary>
    public Guid? DefaultSplitRuleId { get; set; }

    /// <summary>
    /// The people it shares costs with who have no account in it. Current guests only: a
    /// removed or claimed one is filtered out, the way a departed member is out of
    /// <see cref="Users"/>.
    /// </summary>
    public virtual ICollection<GroupGuest> Guests { get; } = [];

    /// <summary>
    /// The shareable links into this group, live and dead alike -- a revoked one is kept so
    /// that opening it can say it was withdrawn.
    /// </summary>
    public virtual ICollection<GroupJoinLink> JoinLinks { get; } = [];

    public required string Name { get; set; }

    /// <summary>
    /// Optional context for people and the filing suggester, such as which trip this is.
    /// Kept non-null so existing groups describe themselves as nothing rather than as an
    /// unknown value while the database is upgraded.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// ISO 4217, and the currency every balance in this group is stated in.
    /// </summary>
    /// <remarks>
    /// Not <c>required</c>, and defaulted here rather than only in the database, because
    /// a group has to have one and there is no sensible moment to ask: every existing
    /// group is in dollars, and a group created without a stated currency means dollars
    /// too. Conversion is out of scope, so a transaction in another currency is refused
    /// rather than converted -- balances that mix currencies are wrong, not merely
    /// unavailable.
    /// </remarks>
    public string Currency { get; init; } = Currencies.Default;

    /// <summary>
    /// The span the group's Activity tab opens on, for every member. A display preference:
    /// nothing in the API reads it.
    /// </summary>
    /// <remarks>
    /// Defaulted here and not in the database. A store default on an enum whose zero is
    /// <see cref="ActivityPeriod.AllTime"/> would have EF read a chosen All time as "not
    /// set" and write This month instead.
    /// </remarks>
    public ActivityPeriod DefaultPeriod { get; set; } = ActivityPeriod.ThisMonth;
}

/// <summary>
/// The currency facts the model needs, in one place so that the entity, the mapping and the
/// migration cannot disagree about them.
/// </summary>
public static class Currencies
{
    /// <summary>What a group is in when nobody said otherwise.</summary>
    public const string Default = "USD";

    /// <summary>ISO 4217 codes are three characters, which is why the column is fixed-length.</summary>
    public const int CodeLength = 3;
}
