using GroupSplit.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.Data;

/// <summary>
/// Keeps each <see cref="ContributionAgreement"/>'s <see cref="ContributionAdjustment"/> rows
/// equal to what its months' expenses say.
/// </summary>
/// <remarks>
/// For a month, let P be the eligible spending and N each participant's share of it, as the
/// expenses' own splits have it. The contributor covers K = min(amount, P) of it first, and
/// what is left, P - K, is shared as before: everybody's share shrinks by the same fraction,
/// K / P, and the contributor takes on what the others no longer carry. So each other
/// participant is credited N * K / P, against the contributor.
/// <para>
/// Two members sharing everything half and half, a 500 commitment, 300 paid by the
/// contributor and 400 by the other: P = 700, K = 500, and the other is credited
/// 350 * 500 / 700 = 250. With the ordinary halves (contributor -50, other +50) that leaves
/// the contributor owing 300 -- the 500 they committed plus half of the 200 left over, less
/// the 300 they paid.
/// </para>
/// <para>
/// Rewritten, never added to: each run computes the month from scratch and changes the rows
/// to match, keeping their ids where the participant is the same. Running it twice, or after
/// an edit that changed nothing, changes nothing.
/// </para>
/// <para>
/// A refund counts in the month it is dated: it lowers P, and a participant whose refunds
/// outweigh their share that month is debited rather than credited. A month with more
/// refunded than spent has no rows.
/// </para>
/// <para>
/// An agreement naming somebody who is not in the group any more is left alone. They left
/// square, so no later edit may change what its rows did to their balance.
/// </para>
/// </remarks>
public static class ContributionAdjustments
{
    /// <summary>The month <paramref name="at"/> falls in, by its UTC date, as the first of it.</summary>
    public static DateOnly MonthOf(DateTimeOffset at) => new(at.UtcDateTime.Year, at.UtcDateTime.Month, 1);

    /// <summary>
    /// When a month's rows are dated: noon UTC on its last day, which is that day in every
    /// time zone from -12 to +11. Fixed, so a balance "through" a day inside the month never
    /// counts them and one through its end always does.
    /// </summary>
    public static DateTimeOffset DateOf(DateOnly month) =>
        new(month.AddMonths(1).AddDays(-1).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    /// <summary>The agreements whose people are all still in the group, as members or guests.</summary>
    public static IQueryable<ContributionAgreement> Current(AppDbContext db) =>
        db.Set<ContributionAgreement>().Where(agreement => agreement.Participants.All(person =>
            db.Set<GroupMembership>().Any(membership => membership.GroupId == agreement.GroupId && membership.UserId == person.Id) ||
            db.Set<GroupGuest>().Any(guest => guest.GroupId == agreement.GroupId && guest.ParticipantUserId == person.Id)));

    /// <summary>
    /// Brings every agreement in the given groups' months up to date. A month an agreement no
    /// longer covers loses its rows.
    /// </summary>
    public static async Task Recompute(AppDbContext db, IReadOnlyCollection<(Guid GroupId, DateOnly Month)> months,
        CancellationToken ct)
    {
        var groupIds = months.Select(month => month.GroupId).Distinct().ToList();
        var agreements = await Current(db)
            .Include(agreement => agreement.Categories)
            .Include(agreement => agreement.Participants)
            .Where(agreement => groupIds.Contains(agreement.GroupId))
            .ToListAsync(ct);
        foreach (var (groupId, month) in months.Distinct())
        {
            foreach (var agreement in agreements.Where(agreement => agreement.GroupId == groupId))
            {
                await Recompute(db, agreement, month, ct);
            }
        }
    }

    /// <summary>
    /// Brings every month of <paramref name="agreement"/> up to date: those it has rows for
    /// and those it covers with spending in them.
    /// </summary>
    public static async Task Recompute(AppDbContext db, ContributionAgreement agreement, CancellationToken ct)
    {
        var start = Start(agreement.StartMonth);
        DateTimeOffset? end = agreement.EndMonth is { } last ? Start(last).AddMonths(1) : null;
        var spent = await db.Set<Expense>()
            .Where(expense => expense.GroupId == agreement.GroupId && expense.DateTime >= start &&
                              (end == null || expense.DateTime < end))
            .Select(expense => new { expense.DateTime.Year, expense.DateTime.Month })
            .Distinct()
            .ToListAsync(ct);
        var written = await db.Set<ContributionAdjustment>()
            .Where(adjustment => adjustment.AgreementId == agreement.Id)
            .Select(adjustment => adjustment.Month)
            .Distinct()
            .ToListAsync(ct);
        foreach (var month in spent.Select(month => new DateOnly(month.Year, month.Month, 1)).Union(written))
        {
            await Recompute(db, agreement, month, ct);
        }
    }

    private static DateTimeOffset Start(DateOnly month) => new(month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static async Task Recompute(AppDbContext db, ContributionAgreement agreement, DateOnly month,
        CancellationToken ct)
    {
        var desired = agreement.Covers(month)
            ? await Credits(db, agreement, month, ct)
            : new Dictionary<Guid, decimal>();

        var existing = await db.Set<ContributionAdjustment>()
            .Include(adjustment => adjustment.Splits)
            .Where(adjustment => adjustment.AgreementId == agreement.Id && adjustment.Month == month)
            .ToListAsync(ct);
        foreach (var adjustment in existing)
        {
            if (!desired.Remove(adjustment.UserId, out var amount))
            {
                db.RemoveRange(adjustment.Splits);
                db.Remove(adjustment);
                continue;
            }

            adjustment.Amount = amount;
            adjustment.Currency = agreement.Currency;
            foreach (var split in adjustment.Splits)
            {
                split.UserId = agreement.ContributorId;
                split.Amount = amount;
            }
        }

        foreach (var (participantId, amount) in desired)
        {
            db.Add(ContributionAdjustment.For(agreement, month, participantId, amount));
        }
    }

    /// <summary>What each other participant is credited for the month, to the cent.</summary>
    internal static async Task<Dictionary<Guid, decimal>> Credits(AppDbContext db, ContributionAgreement agreement,
        DateOnly month, CancellationToken ct)
    {
        var shares = await Eligible(db, agreement, month)
            .SelectMany(expense => expense.Splits)
            .GroupBy(split => split.UserId)
            .Select(group => new { UserId = group.Key, Amount = group.Sum(split => split.Amount) })
            .ToListAsync(ct);
        return Credits(agreement.ContributorId, agreement.Amount, shares.ToDictionary(share => share.UserId, share => share.Amount));
    }

    /// <summary>
    /// The arithmetic on its own: each other participant's share times K / P, rounded so the
    /// credits add up to their exact total rounded to the cent.
    /// </summary>
    public static Dictionary<Guid, decimal> Credits(Guid contributorId, decimal amount, IReadOnlyDictionary<Guid, decimal> shares)
    {
        var credits = new Dictionary<Guid, decimal>();
        var total = shares.Values.Sum();
        if (total <= 0 || amount <= 0)
        {
            return credits;
        }

        var covered = Math.Min(amount, total);
        var exact = shares
            .Where(share => share.Key != contributorId)
            .Select(share => (UserId: share.Key, Cents: share.Value * covered / total * 100))
            .ToList();
        var whole = exact.Select(credit => (credit.UserId, Cents: Math.Floor(credit.Cents), Fraction: credit.Cents - Math.Floor(credit.Cents)))
            .ToList();
        var leftover = (int)(Math.Round(exact.Sum(credit => credit.Cents), MidpointRounding.AwayFromZero) - whole.Sum(credit => credit.Cents));
        foreach (var credit in whole.OrderByDescending(credit => credit.Fraction).ThenBy(credit => credit.UserId))
        {
            var cents = credit.Cents + (leftover-- > 0 ? 1 : 0);
            if (cents != 0)
            {
                credits[credit.UserId] = cents / 100;
            }
        }

        return credits;
    }

    /// <summary>
    /// The month's expenses the agreement covers: in its categories and currency, paid by a
    /// participant, with nobody but participants sharing them.
    /// </summary>
    public static IQueryable<Expense> Eligible(AppDbContext db, ContributionAgreement agreement, DateOnly month)
    {
        var start = Start(month);
        var end = start.AddMonths(1);
        var categoryIds = agreement.Categories.Select(category => category.Id).ToList();
        var participantIds = agreement.Participants.Select(user => user.Id).ToList();
        return db.Set<Expense>()
            .Where(expense => expense.GroupId == agreement.GroupId && expense.Currency == agreement.Currency &&
                              expense.DateTime >= start && expense.DateTime < end &&
                              expense.CategoryId != null && categoryIds.Contains(expense.CategoryId.Value) &&
                              participantIds.Contains(expense.UserId) &&
                              expense.Splits.All(split => participantIds.Contains(split.UserId)));
    }
}
