using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services;

/// <summary>
/// A member's fixed monthly contribution toward some of a group's spending (#524). The
/// balances it changes are written by <see cref="ContributionAdjustments"/> when the
/// agreement or its months' expenses are saved; this only keeps the agreements.
/// </summary>
public interface IContributionAgreementService
{
    Task<List<ContributionAgreementResponse>> InGroup(Guid groupId, CancellationToken ct = default);

    Task<ContributionAgreementResponse> Create(ContributionAgreementRequest request, CancellationToken ct = default);

    Task<ContributionAgreementResponse> Update(Guid id, ContributionAgreementRequest request,
        CancellationToken ct = default);

    /// <summary>Removes the agreement and what it did to every month, as if it had never been made.</summary>
    Task Delete(Guid id, CancellationToken ct = default);
}

internal sealed class ContributionAgreementService(
    ICurrentUser userContext,
    AppDbContext dbContext,
    IGroupParticipants participants,
    TimeProvider clock) : IContributionAgreementService
{
    public async Task<List<ContributionAgreementResponse>> InGroup(Guid groupId, CancellationToken ct = default)
    {
        await GroupOf(groupId, ct);
        var agreements = await Agreements()
            .Where(agreement => agreement.GroupId == groupId)
            .OrderByDescending(agreement => agreement.StartMonth)
            .ToListAsync(ct);

        var described = new List<ContributionAgreementResponse>();
        foreach (var agreement in agreements)
        {
            described.Add(await Describe(agreement, ct));
        }

        return described;
    }

    public async Task<ContributionAgreementResponse> Create(ContributionAgreementRequest request,
        CancellationToken ct = default)
    {
        var group = await GroupOf(request.GroupId, ct);
        var agreement = new ContributionAgreement
        {
            GroupId = group.Id,
            CreatedById = userContext.User.Id
        };
        await Apply(agreement, group, request, ct);
        dbContext.Add(agreement);
        await dbContext.SaveChangesAsync(ct);
        return await Describe(agreement, ct);
    }

    public async Task<ContributionAgreementResponse> Update(Guid id, ContributionAgreementRequest request,
        CancellationToken ct = default)
    {
        var agreement = await Existing(id, ct);
        if (request.GroupId != agreement.GroupId)
        {
            throw Invalid("An agreement stays in the group it was made in.");
        }

        await RefuseIfSomebodyLeft(agreement, ct);
        await Apply(agreement, await GroupOf(agreement.GroupId, ct), request, ct);
        await dbContext.SaveChangesAsync(ct);
        return await Describe(agreement, ct);
    }

    public async Task Delete(Guid id, CancellationToken ct = default)
    {
        var agreement = await Existing(id, ct);
        // Explicitly rather than by the cascade, so the rows go in this save on every
        // provider and the change tracker does not keep stale ones.
        var adjustments = await dbContext.Set<ContributionAdjustment>()
            .Include(adjustment => adjustment.Splits)
            .Where(adjustment => adjustment.AgreementId == agreement.Id)
            .ToListAsync(ct);
        if (adjustments.Count > 0)
        {
            await RefuseIfSomebodyLeft(agreement, ct);
        }

        dbContext.RemoveRange(adjustments.SelectMany(adjustment => adjustment.Splits));
        dbContext.RemoveRange(adjustments);
        dbContext.Remove(agreement);
        await dbContext.SaveChangesAsync(ct);
    }

    /// <summary>
    /// They left square, and changing or deleting the agreement would restate what it had
    /// credited them or taken on for them.
    /// </summary>
    private async Task RefuseIfSomebodyLeft(ContributionAgreement agreement, CancellationToken ct)
    {
        if (!await ContributionAdjustments.Current(dbContext).AnyAsync(current => current.Id == agreement.Id, ct))
        {
            throw new ConflictException(ErrorCodes.ContributionAgreementClosed,
                "Somebody in this contribution has left the group, so it can no longer be changed. " +
                "Make a new one for the people still here.");
        }
    }

    private IQueryable<ContributionAgreement> Agreements() => dbContext.Set<ContributionAgreement>()
        .Include(agreement => agreement.Categories)
        .Include(agreement => agreement.Participants);

    private async Task<Group> GroupOf(Guid groupId, CancellationToken ct)
    {
        var callerId = userContext.User.Id;
        return await dbContext.Set<Group>()
                   .FirstOrDefaultAsync(group => group.Id == groupId && group.Users.Any(u => u.Id == callerId), ct)
               ?? throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");
    }

    private async Task<ContributionAgreement> Existing(Guid id, CancellationToken ct)
    {
        var callerId = userContext.User.Id;
        return await Agreements()
                   .FirstOrDefaultAsync(agreement => agreement.Id == id &&
                                                     agreement.Group.Users.Any(u => u.Id == callerId), ct)
               // Another group's says what a missing one says.
               ?? throw new NotFoundException(ErrorCodes.ContributionAgreementNotFound,
                   "Contribution agreement not found.");
    }

    private async Task Apply(ContributionAgreement agreement, Group group, ContributionAgreementRequest request,
        CancellationToken ct)
    {
        if (request.StartMonth.Day != 1 || request.EndMonth is { Day: not 1 })
        {
            throw Invalid("Months are given as the first of the month.");
        }

        if (request.EndMonth < request.StartMonth)
        {
            throw Invalid("The last month comes before the first.");
        }

        var categoryIds = request.CategoryIds.Distinct().ToList();
        var categories = await dbContext.Set<Category>()
            .Where(category => categoryIds.Contains(category.Id) && category.Group.Id == group.Id)
            .ToListAsync(ct);
        if (categoryIds.Count == 0 || categories.Count != categoryIds.Count)
        {
            throw Invalid("Name at least one of the group's categories.");
        }

        var participantIds = request.ParticipantIds.Append(request.ContributorId).Distinct().ToList();
        var inGroup = await participants.IdsOf(group.Id, ct);
        if (participantIds.Count < 2 || participantIds.Any(participantId => !inGroup.Contains(participantId)))
        {
            throw Invalid("Name the contributor and at least one other person in the group.");
        }

        var currency = string.IsNullOrWhiteSpace(request.Currency)
            ? group.Currency
            : request.Currency.Trim().ToUpperInvariant();
        await RefuseOverlap(agreement, group.Id, currency, request.StartMonth, request.EndMonth, categoryIds, ct);

        var people = await dbContext.Set<User>()
            .Where(user => participantIds.Contains(user.Id))
            .ToListAsync(ct);

        agreement.ContributorId = request.ContributorId;
        agreement.Amount = request.Amount;
        agreement.Currency = currency;
        agreement.StartMonth = request.StartMonth;
        agreement.EndMonth = request.EndMonth;
        Replace(agreement.Categories, categories);
        Replace(agreement.Participants, people);
    }

    /// <summary>
    /// Changes a collection to hold exactly <paramref name="wanted"/>, leaving the members it
    /// keeps alone so the join rows that did not change are not rewritten.
    /// </summary>
    private static void Replace<T>(ICollection<T> current, IReadOnlyCollection<T> wanted) where T : Entity
    {
        foreach (var stale in current.Where(item => wanted.All(other => other.Id != item.Id)).ToList())
        {
            current.Remove(stale);
        }

        foreach (var missing in wanted.Where(item => current.All(other => other.Id != item.Id)))
        {
            current.Add(missing);
        }
    }

    private async Task RefuseOverlap(ContributionAgreement agreement, Guid groupId, string currency, DateOnly start,
        DateOnly? end, IReadOnlyCollection<Guid> categoryIds, CancellationToken ct)
    {
        var overlapping = await dbContext.Set<ContributionAgreement>()
            .Where(other => other.GroupId == groupId && other.Id != agreement.Id && other.Currency == currency &&
                            (end == null || other.StartMonth <= end) &&
                            (other.EndMonth == null || other.EndMonth >= start) &&
                            other.Categories.Any(category => categoryIds.Contains(category.Id)))
            .AnyAsync(ct);
        if (overlapping)
        {
            throw new ConflictException(ErrorCodes.ContributionAgreementOverlaps,
                "Another agreement already covers one of these categories in those months.");
        }
    }

    private async Task<ContributionAgreementResponse> Describe(ContributionAgreement agreement, CancellationToken ct)
    {
        var month = ContributionAdjustments.MonthOf(clock.GetUtcNow());
        var spent = agreement.Covers(month)
            ? await ContributionAdjustments.Eligible(dbContext, agreement, month).SumAsync(expense => expense.Amount, ct)
            : 0;

        var contributor = agreement.Participants.First(user => user.Id == agreement.ContributorId);
        return new ContributionAgreementResponse(
            agreement.Id,
            new ContributionAgreementRequest
            {
                GroupId = agreement.GroupId,
                ContributorId = agreement.ContributorId,
                Amount = agreement.Amount,
                Currency = agreement.Currency,
                StartMonth = agreement.StartMonth,
                EndMonth = agreement.EndMonth,
                CategoryIds = agreement.Categories.Select(category => category.Id).ToList(),
                ParticipantIds = agreement.Participants.Select(user => user.Id).ToList()
            },
            People.Display(contributor),
            agreement.Categories.OrderBy(category => category.Name)
                .Select(category => new ContributionAgreementName(category.Id, category.Name)).ToList(),
            agreement.Participants.Select(user => new ContributionAgreementName(user.Id, People.Display(user)))
                .OrderBy(person => person.Name).ToList(),
            spent,
            Math.Min(spent, agreement.Amount));
    }

    private static ValidationException Invalid(string message) =>
        new(ErrorCodes.ContributionAgreementInvalid, message);
}
