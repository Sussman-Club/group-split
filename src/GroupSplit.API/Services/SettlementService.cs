using GroupSplit.API.Services.Push;
using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Services;

/// <summary>
/// Settling your own position in a group up, in one action.
/// </summary>
/// <remarks>
/// The Settle button records one repayment between the caller and one other member. This
/// records all of them at once: the same transfers, decided the same way, written together
/// instead of one dialog at a time.
/// <para>
/// Every payment settling up writes has the caller on one end of it. That is the whole shape
/// of it: a member can say what they paid and what they were paid, because both are things
/// they were there for. A group-wide version would have one person recording money moving
/// between two others on their behalf, which is not what a button called Settle Up should
/// quietly do.
/// </para>
/// <para>
/// Recording money between two other members is possible, but only by asking for it by name
/// -- see <see cref="ISettlementService.RecordRepayment"/>. Keeping it a separate call is the
/// point: settling up stays personal, and stating something about two other people stays
/// something you had to mean.
/// </para>
/// <para>
/// It settles the caller's whole outstanding position, or the position through a day, and it
/// keeps no bookkeeping of its own either way. Balances are cumulative and self-correcting:
/// pay what the balance says, and it goes to zero. Through a day the balance counts the
/// expenses dated up to it and the settlements made for it, and later ones only as far as
/// they pay it down, so paying it zeroes that period and a second settling-up of the same
/// period has nothing left to write. The day is remembered on the payments as
/// <see cref="Transfer.CoversThrough"/>, as a statement of what they were for -- never as a
/// list of expenses they paid, which an edit, a deletion or a back-dated expense would
/// quietly make untrue.
/// </para>
/// </remarks>
public interface ISettlementService
{
    /// <summary>
    /// Records every repayment between the caller and the rest of the group, in one go.
    /// </summary>
    Task<SettleUpResponse> SettleUp(Guid groupId, SettleUpRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records one repayment between the caller and one other member, in the direction the
    /// request states.
    /// </summary>
    Task Settle(Guid groupId, SettleRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records one repayment between two members, both named, whichever of them the caller
    /// is -- including neither.
    /// </summary>
    /// <remarks>
    /// The exception to everything said above, and the reason it is a separate call rather
    /// than a looser <see cref="SettleUp"/>: settling up stays personal, and a member who
    /// wants to state something about two other people has to say so explicitly.
    /// <para>
    /// What it is for is a ledger the group already agreed on -- months closed years ago in
    /// a spreadsheet, moving in. Balances are cumulative, so those repayments have to be
    /// written for the imbalance their expenses carry to ever clear, and the person moving
    /// them is on neither end of most of them.
    /// </para>
    /// </remarks>
    Task<SettlementPayment> RecordRepayment(Guid groupId, RecordRepaymentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// How the caller clears everything, in the fewest payments, across every group at once.
    /// </summary>
    /// <remarks>
    /// The per-group minimisation the balances view already runs, run over every group and
    /// then added up by person. That last step is the whole point: a balance belongs to a
    /// group, but a payment belongs to a person, and somebody who owes the same friend in
    /// two groups pays them once.
    /// </remarks>
    Task<SettlementPlanResponse> GetPlan(CancellationToken cancellationToken = default);

    /// <summary>
    /// The same plan through a day: what clears everything dated up to it, after every
    /// settlement already made. Null is the whole of it, as the overload without it is.
    /// </summary>
    Task<SettlementPlanResponse> GetPlan(Cutoff? cutoff, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records one payment between the caller and one other person, spread over whichever
    /// groups the debt between them lives in, in a single save.
    /// </summary>
    /// <exception cref="ConflictException">
    /// There is nothing outstanding between the two of them in that direction.
    /// </exception>
    Task<SettleWithPersonResponse> SettleWithPerson(SettleWithPersonRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Every repayment the caller was party to, in any group, newest first.
    /// </summary>
    /// <remarks>
    /// It answers "did I already pay this?", which is the question that stops people
    /// settling twice, and which until now could only be answered by opening each group's
    /// activity in turn.
    /// </remarks>
    Task<IQueryable<SettlementResponse>> GetHistory(CancellationToken cancellationToken = default);

    /// <summary>
    /// What a settlement made through a day covers, as things stand now -- or null when it
    /// claims no period, is not a settlement, or is not one the caller can see.
    /// </summary>
    /// <param name="utcOffsetMinutes">
    /// The reader's offset from UTC, which says when the day ends. See <see cref="Cutoff"/>.
    /// </param>
    Task<SettlementCoverage?> GetCoverage(Guid transactionId, int utcOffsetMinutes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The caller's position in one of their groups -- the whole of it, or through a day --
    /// or null when the group is not one of theirs.
    /// </summary>
    /// <remarks>
    /// Through a day, settlements made for after it count only as far as they pay down what
    /// the period left; see <see cref="IDebtCalculationService.GetUserBalanceThrough"/>.
    /// </remarks>
    Task<UserGroupBalanceResponse?> GetPosition(Guid groupId, Cutoff? cutoff,
        CancellationToken cancellationToken = default);
}

public class SettlementService(
    ICurrentUser userContext,
    IGroupService groups,
    IDebtCalculationService debtCalculator,
    IGroupParticipants participants,
    AppDbContext context,
    TimeProvider clock,
    PushNotificationQueue notifications,
    IAccountDataGuard accountData,
    IEntryChannel entryChannel) : ISettlementService
{
    private async Task NotifySettlements(CancellationToken ct)
    {
        var pending = context.ChangeTracker.Entries<Transfer>().Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity).GroupBy(t => t.GroupId);
        foreach (var group in pending)
        {
            var recipients = group.SelectMany(t => t.Splits.Select(s => s.UserId).Append(t.UserId)).Distinct().ToArray();
            await notifications.ForGroup(PushNotificationKind.Settlement, group.Key, userContext.User.Id, ct,
                recipients: recipients);
        }
    }

    public async Task<SettleUpResponse> SettleUp(Guid groupId, SettleUpRequest request,
        CancellationToken cancellationToken = default)
    {
        // Balances are read after the lock, so a second press waits for the first one's
        // repayments and is then told there is nothing left, rather than paying it again.
        // Everybody in the group is locked, not only the caller: the other end of each
        // repayment settling up at the same moment would otherwise read the same balance
        // and pay the same debt from their side.
        // Somebody outside the group is turned away before any of its members' accounts is
        // locked, or anybody could hold up a stranger's writes by naming their group.
        if (!await (await groups.GetGroupById(groupId, cancellationToken)).AnyAsync(cancellationToken))
        {
            throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");
        }

        var everybody = await participants.IdsOf(groupId, cancellationToken);
        await using var lease = await accountData.Acquire(userContext.User.Id, everybody, cancellationToken);

        // Scoped to the caller's own groups, so a group they are not in is not found rather
        // than empty -- an empty answer here would read as "already settled".
        var group = await (await groups.GetGroupById(groupId, cancellationToken))
                        .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");

        group.RefuseIfPersonalOf(userContext.User.Id);

        var cutoff = Cutoff.Of(request.Through, request.UtcOffset);

        // The same calculation the group's balances view shows, and deliberately not the
        // amounts a client might send: between somebody opening the dialog and pressing the
        // button, another expense can land.
        var position = await GetPosition(groupId, cutoff, cancellationToken)
                       ?? throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");

        var payments = position.Payments(userContext.User.Id);

        if (payments.Count is 0)
        {
            throw new ConflictException(ErrorCodes.SettlementNothingToSettle, cutoff is null
                ? "You are already square with everybody in this group."
                : $"You are already square with everybody in this group for everything through {cutoff.Through:d MMM yyyy}.");
        }

        var date = (request.Date ?? clock.GetUtcNow()).ToUniversalTime();

        var description = request.Description?.Trim() is { Length: > 0 } note ? note : null;

        var members = await MembersIn(payments, cancellationToken);

        foreach (var payment in payments)
        {
            context.Add(group.SettlementBetween(members[payment.FromUserId], members[payment.ToUserId],
                payment.Amount, date, userContext.User, entryChannel.SourceFor(TransactionSource.Manual),
                description, cutoff?.Through, payment.Currency));
        }

        // One save. Half a settling-up would leave somebody looking at a balance that had
        // moved for some of the people in it and not the others, with no way to tell which.
        foreach (var payment in payments)
        {
            await SettlementRequestResolution.ResolveMatching(context, clock, payment.FromUserId, payment.ToUserId,
                [new GroupDebt(groupId, group.Name, payment.Amount)], payment.Currency, cancellationToken);
        }

        await NotifySettlements(cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        return new SettleUpResponse
        {
            Payments = payments,
            Date = date,
            Description = description,
            CoversThrough = cutoff?.Through
        };
    }

    public Task Settle(Guid groupId, SettleRequest request,
        CancellationToken cancellationToken = default)
    {
        var callerId = userContext.User.Id;

        // Both sides can record one now, and which side this is comes from the request
        // rather than from the balance. Under "owed to you" the caller is the creditor and
        // the money moves from the other member to them; under "you owe" they are the
        // debtor saying they have paid, and it moves the other way. Reading the direction
        // off the balance instead would get the debtor's case exactly backwards -- they are
        // acting precisely while the balance still says they owe.
        //
        // One row either way, where a settlement used to be a matched pair of a positive
        // and a negative transaction hung off a pseudo-rule; a pair is two chances to write
        // half a settlement.
        var (fromUserId, toUserId) = request.Direction is SettlementDirection.YouPaidThem
            ? (callerId, request.UserId)
            : (request.UserId, callerId);

        return Record(groupId, fromUserId, toUserId, request.Amount, request.Date,
            request.Description, request.Through, request.Currency, cancellationToken);
    }

    public async Task<SettlementPayment> RecordRepayment(Guid groupId,
        RecordRepaymentRequest request, CancellationToken cancellationToken = default)
    {
        var (from, to, currency) = await Record(groupId, request.FromUserId, request.ToUserId, request.Amount,
            request.Date, request.Description, request.Through, request.Currency, cancellationToken);

        return new SettlementPayment
        {
            FromUserId = from.Id,
            FromUserName = $"{from.FirstName} {from.LastName}".Trim(),
            ToUserId = to.Id,
            ToUserName = $"{to.FirstName} {to.LastName}".Trim(),
            Amount = request.Amount,
            Currency = currency
        };
    }

    /// <summary>
    /// Writes one repayment between two participants of a group: what settling with one
    /// member and recording a repayment between any two both come down to.
    /// </summary>
    private async Task<(User From, User To, string Currency)> Record(Guid groupId, Guid fromUserId, Guid toUserId,
        decimal amount, DateTimeOffset? date, string? description, DateOnly? coversThrough, string? currency,
        CancellationToken cancellationToken)
    {
        // Somebody outside the group is turned away before anybody's account is locked, as in
        // SettleUp, and only people the group records money against are locked: naming a
        // stranger's id held up their writes until the refusal came back (#456).
        if (!await (await groups.GetGroupById(groupId, cancellationToken)).AnyAsync(cancellationToken))
        {
            throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");
        }

        var people = await participants.IdsOf(groupId, cancellationToken);

        // Both ends of the payment, so a second press waits for the first and then meets
        // RefuseRepeat below. An end that is not in the group is refused below, unlocked.
        await using var lease = await accountData.Acquire(userContext.User.Id,
            new[] { fromUserId, toUserId }.Where(people.Contains), cancellationToken);

        // Scoped to the caller's own groups, as everywhere else: a group they are not in is
        // not found, rather than one they can write repayments into.
        var group = await (await groups.GetGroupById(groupId, cancellationToken))
                        .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");

        group.RefuseIfPersonalOf(userContext.User.Id);

        if (fromUserId == toUserId)
        {
            throw new ConflictException(ErrorCodes.SettlementWithSelf,
                "A settlement needs two different people.");
        }

        // Participants, not only members, at either end: the members record what a guest
        // pays and is paid -- to a member, or to another guest. Somebody who has gone is not.
        var from = await participants.Find(group.Id, fromUserId, cancellationToken)
                   ?? throw new NotFoundException(ErrorCodes.UserNotFound,
                       "The person who paid is not in this group.");

        var to = await participants.Find(group.Id, toUserId, cancellationToken)
                 ?? throw new NotFoundException(ErrorCodes.UserNotFound,
                     "The person who was paid is not in this group.");

        // Whatever the caller says, not what a balance implies. Nothing is checked against
        // what is outstanding: a group entering its history writes repayments for months
        // whose expenses are already in, and a repayment that overshoots today's balance is
        // an ordinary thing anyway -- somebody rounding up, or paying ahead.
        //
        // The stated date, or now. A payment made on the 30th and typed in on the 3rd
        // belongs to the month it settled, not the one somebody got round to it in.
        var paymentCurrency = string.IsNullOrWhiteSpace(currency)
            ? await OnlyCurrencyOf(group, cancellationToken)
            : currency.Trim().ToUpperInvariant();
        if (!CurrencyPrecision.IsValidAmount(amount, paymentCurrency))
        {
            throw new ValidationException(ErrorCodes.ValidationFailed, "Amount must use the currency's decimal precision.");
        }

        if (paymentCurrency != group.Currency && !await context.Set<Transaction>().AnyAsync(
                transaction => transaction.GroupId == groupId && transaction.Currency == paymentCurrency,
                cancellationToken))
        {
            throw new ConflictException(ErrorCodes.CurrencyMismatch, "This group has no activity in that currency.");
        }

        var when = (date ?? clock.GetUtcNow()).ToUniversalTime();
        var note = description?.Trim() is { Length: > 0 } trimmed ? trimmed : null;

        await RefuseRepeat(from.Id, to.Id, amount, paymentCurrency, when, note, coversThrough, group.Id, cancellationToken);

        context.Add(group.SettlementBetween(from, to, amount, when,
            userContext.User, entryChannel.SourceFor(TransactionSource.Manual), note, coversThrough, paymentCurrency));

        await SettlementRequestResolution.ResolveMatching(context, clock, from.Id, to.Id,
            [new GroupDebt(groupId, group.Name, amount)], paymentCurrency, cancellationToken);
        await NotifySettlements(cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        return (from, to, paymentCurrency);
    }

    /// <summary>
    /// What a payment that names no currency is in: the one the group has activity in, or its
    /// default before there is any. With several it has to be said. An app from before groups
    /// had more than one leaves it out, and guessing would settle the wrong debt.
    /// </summary>
    private async Task<string> OnlyCurrencyOf(Group group, CancellationToken ct)
    {
        var used = await context.Set<Transaction>()
            .Where(transaction => transaction.GroupId == group.Id)
            .Select(transaction => transaction.Currency)
            .Distinct()
            .Take(2)
            .ToListAsync(ct);
        return used.Count switch
        {
            0 => group.Currency,
            1 => used[0],
            _ => throw new ValidationException(ErrorCodes.ValidationFailed, "Choose the currency of this payment.")
        };
    }

    /// <summary>
    /// Refuses a repayment identical to one written within a minute of it: the same two
    /// people, amount, note and period. That is a double submit, not a second payment.
    /// </summary>
    /// <remarks>
    /// The lock alone does not catch it when the amount is stated: paying 40 of 100 twice
    /// finds 60 still owed the second time, and would write a second 40. A payment spread
    /// over several groups is written with one date, so it is compared by its total at that
    /// date. A genuine second payment of the same amount within the minute is refused too,
    /// and the message says how to record it.
    /// </remarks>
    /// <param name="groupId">The group the repayment is in, or null for one spread over several.</param>
    private async Task RefuseRepeat(Guid fromUserId, Guid toUserId, decimal amount, string currency, DateTimeOffset date,
        string? description, DateOnly? coversThrough, Guid? groupId, CancellationToken ct)
    {
        var earliest = date - RepeatWindow;
        var latest = date + RepeatWindow;

        var totals = await context.Set<Transfer>()
            .Where(transfer => transfer.UserId == fromUserId
                               && transfer.Splits.Any(split => split.UserId == toUserId)
                               && transfer.Currency == currency
                               && (groupId == null || transfer.GroupId == groupId)
                               && transfer.DateTime >= earliest && transfer.DateTime <= latest
                               && transfer.Description == description
                               && transfer.CoversThrough == coversThrough)
            .GroupBy(transfer => transfer.DateTime)
            .Select(payment => payment.Sum(transfer => transfer.Amount))
            .ToListAsync(ct);

        if (totals.Contains(amount))
        {
            throw new ConflictException(ErrorCodes.SettlementAlreadyRecorded,
                "This repayment was just recorded. If it was a second payment, add a note to tell them apart.");
        }
    }

    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(1);

    public Task<SettlementPlanResponse> GetPlan(CancellationToken cancellationToken = default) =>
        GetPlan(null, cancellationToken);

    public async Task<SettlementPlanResponse> GetPlan(Cutoff? cutoff, CancellationToken cancellationToken = default)
    {
        var (youPay, owedToYou) = await PlanSides(cutoff, cancellationToken);

        var currencies = youPay.Select(person => person.Currency).Concat(owedToYou.Select(person => person.Currency))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(currency =>
            {
                var youOwe = youPay.Where(person => person.Currency == currency).Sum(person => person.Amount);
                var owed = owedToYou.Where(person => person.Currency == currency).Sum(person => person.Amount);
                return new CurrencyPosition(currency, owed - youOwe, owed, youOwe);
            }).ToArray();
        var primary = currencies.FirstOrDefault(position => position.Currency == "USD");

        var callerId = userContext.User.Id;

        // The newest repayment the caller was on either end of, in any group. Null when
        // they have never settled, which is a different thing from having settled long ago
        // and is why the screen can say "never" rather than showing nothing.
        //
        // Two reads, one per end, each from the caller's own rows, and the newest picked
        // here. Asked as one OR with a newest-first LIMIT 1, Postgres walked the date index
        // backwards through every transaction there is -- all of them, for somebody who has
        // never settled -- and a bare MAX(DateTime) is planned the same way. Without an
        // ordering to satisfy it reads the caller's rows by their own index instead, and a
        // person's settlements are few.
        var paid = await context.Set<Transfer>()
            .Where(transfer => transfer.UserId == callerId)
            .Select(transfer => (DateTimeOffset?)transfer.DateTime)
            .ToListAsync(cancellationToken);

        var paidTo = await context.Set<TransactionSplit>()
            .Where(split => split.UserId == callerId && split.Transaction is Transfer)
            .Select(split => (DateTimeOffset?)split.Transaction.DateTime)
            .ToListAsync(cancellationToken);

        var lastSettled = paid.Concat(paidTo).Max();

        return new SettlementPlanResponse(primary?.Net ?? 0, primary?.OwedToYou ?? 0,
            primary?.YouOwe ?? 0, youPay, owedToYou, lastSettled)
        { Currencies = currencies };
    }

    private static ConflictException NothingToSettle(Cutoff? cutoff) =>
        new(ErrorCodes.SettlementNothingToSettle, cutoff is null
            ? "There is nothing outstanding between the two of you in that direction."
            : $"There is nothing outstanding between the two of you in that direction for everything through {cutoff.Through:d MMM yyyy}.");

    public async Task<SettleWithPersonResponse> SettleWithPerson(SettleWithPersonRequest request,
        CancellationToken cancellationToken = default)
    {
        var caller = userContext.User;

        // Somebody the caller has nothing outstanding with -- a stranger among them -- is
        // refused before their account is locked: naming any id held up that person's writes
        // until the refusal came back (#456). The plan is read again under the lock below.
        if (request.UserId != caller.Id)
        {
            var (paying, owed) = await PlanSides(Cutoff.Of(request.Through, request.UtcOffset), cancellationToken);
            if (paying.Concat(owed).All(entry => entry.UserId != request.UserId))
            {
                throw NothingToSettle(Cutoff.Of(request.Through, request.UtcOffset));
            }
        }

        // Both ends, as in SettleUp. A second press waits for the first, then finds nothing
        // outstanding when the first paid it all, or meets RefuseRepeat when it paid part.
        await using var lease = await accountData.Acquire(caller.Id, [request.UserId], cancellationToken);

        if (request.UserId == caller.Id)
        {
            throw new ConflictException(ErrorCodes.SettlementWithSelf,
                "A settlement needs two different people.");
        }

        var cutoff = Cutoff.Of(request.Through, request.UtcOffset);

        // Through a day, what is outstanding with them -- and so which groups the payment is
        // spread over, and how much each takes -- is what is owed for that period after
        // everything already paid.
        var (youPay, owedToYou) = await PlanSides(cutoff, cancellationToken);

        // Which list the person has to be in follows from the direction stated on the
        // request, not from a balance read a second time: somebody recording "I paid them"
        // is acting precisely while the balance still says they owe.
        var side = request.Direction is SettlementDirection.YouPaidThem ? youPay : owedToYou;

        var matches = side.Where(entry => entry.UserId == request.UserId).ToList();
        if (matches.Count > 1 && string.IsNullOrWhiteSpace(request.Currency))
        {
            throw new ValidationException(ErrorCodes.ValidationFailed, "Choose the currency of this payment.");
        }
        var requestedCurrency = string.IsNullOrWhiteSpace(request.Currency)
            ? matches.Count == 1 ? matches[0].Currency : "USD"
            : request.Currency.Trim();
        var person = matches.FirstOrDefault(entry =>
            string.Equals(entry.Currency, requestedCurrency, StringComparison.OrdinalIgnoreCase))
                     ?? throw NothingToSettle(cutoff);

        var date = (request.Date ?? clock.GetUtcNow()).ToUniversalTime();
        var description = request.Description?.Trim() is { Length: > 0 } note ? note : null;

        var (fromUserId, toUserId) = request.Direction is SettlementDirection.YouPaidThem
            ? (caller.Id, request.UserId)
            : (request.UserId, caller.Id);

        await RefuseRepeat(fromUserId, toUserId, request.Amount, person.Currency, date, description, cutoff?.Through, null,
            cancellationToken);

        if (!CurrencyPrecision.IsValidAmount(request.Amount, person.Currency))
        {
            throw new ValidationException(ErrorCodes.ValidationFailed, "Amount must use the currency's decimal precision.");
        }

        var allocations = Allocate(person, request.Amount);

        var groups = await context.Set<Group>()
            .Include(@group => @group.Users)
            .Where(@group => allocations.Select(allocation => allocation.GroupId).Contains(@group.Id))
            .ToDictionaryAsync(@group => @group.Id, cancellationToken);

        var other = await context.Set<User>()
                        .FirstOrDefaultAsync(user => user.Id == request.UserId, cancellationToken)
                    ?? throw new NotFoundException(ErrorCodes.UserNotFound, "That person was not found.");

        var (from, to) = request.Direction is SettlementDirection.YouPaidThem
            ? (caller, other)
            : (other, caller);

        foreach (var allocation in allocations)
        {
            context.Add(groups[allocation.GroupId].SettlementBetween(from, to, allocation.Amount, date,
                caller, entryChannel.SourceFor(TransactionSource.Manual), description, cutoff?.Through,
                person.Currency));
        }

        // One save for the whole payment. Two groups disagreeing about whether a single
        // transfer happened is the failure this screen exists to prevent, not to introduce.
        await SettlementRequestResolution.ResolveMatching(context, clock, from.Id, to.Id, allocations, person.Currency, cancellationToken);
        await NotifySettlements(cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        return new SettleWithPersonResponse(
            other.Id,
            $"{other.FirstName} {other.LastName}".Trim(),
            request.Amount,
            request.Direction,
            date,
            description,
            allocations,
            cutoff?.Through)
        { Currency = person.Currency };
    }

    public async Task<IQueryable<SettlementResponse>> GetHistory(
        CancellationToken cancellationToken = default)
    {
        var callerId = userContext.User.Id;
        var mine = await groups.GetAllGroups(cancellationToken);

        // Scoped to the caller's own groups, and then to the transfers they were party to.
        // A repayment between two other members belongs to the group's history; this is a
        // list of payments somebody made or received.
        return from transfer in context.Set<Transfer>()
               where mine.Any(@group => @group.Id == transfer.GroupId)
                     && (transfer.UserId == callerId ||
                         transfer.Splits.Any(split => split.UserId == callerId))
               from split in transfer.Splits
               select new SettlementResponse
               {
                   Id = transfer.Id,
                   GroupId = transfer.GroupId,
                   GroupName = transfer.Group.Name,
                   FromUserId = transfer.UserId,
                   FromUserName = transfer.User.FirstName +
                                  (transfer.User.LastName != null ? " " + transfer.User.LastName : ""),
                   ToUserId = split.UserId,
                   ToUserName = split.User.FirstName +
                                (split.User.LastName != null ? " " + split.User.LastName : ""),
                   Amount = transfer.Amount,
                   Currency = transfer.Currency,
                   DateTime = transfer.DateTime,
                   Description = transfer.Description,
                   PaidByYou = transfer.UserId == callerId,
                   CoversThrough = transfer.CoversThrough
               };
    }

    public async Task<SettlementCoverage?> GetCoverage(Guid transactionId, int utcOffsetMinutes,
        CancellationToken cancellationToken = default)
    {
        var mine = await groups.GetAllGroups(cancellationToken);

        var transfer = await context.Set<Transfer>()
            .Where(candidate => candidate.Id == transactionId && mine.Any(@group => @group.Id == candidate.GroupId))
            .Select(candidate => new
            {
                GroupId = candidate.GroupId,
                candidate.CoversThrough,
                candidate.Currency,
                PayerId = candidate.UserId,
                RecipientId = candidate.Splits.Select(split => split.UserId).FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (transfer?.CoversThrough is not { } through)
        {
            return null;
        }

        // Where the period starts: after the last day an earlier settlement the payer was part
        // of covered, whoever it was with and whichever way it went. Not the pair, because who
        // pays whom is an artifact of the minimised plan and changes month to month: a payer
        // who was owed in August and squared it with somebody else has no August settlement
        // with this recipient. Not the recipient's, because the recipient may settle with
        // somebody every month, which would hide a month the payer really did owe.
        var previous = await context.Set<Transfer>()
            .Where(other => other.GroupId == transfer.GroupId && other.Currency == transfer.Currency &&
                            other.CoversThrough != null && other.CoversThrough < through &&
                            (other.UserId == transfer.PayerId ||
                             other.Splits.Any(split => split.UserId == transfer.PayerId)))
            .MaxAsync(other => other.CoversThrough, cancellationToken);

        // Whether the period is square between these two now: what the plan through the day
        // still has the payer paying the recipient. Between them and nobody else -- what the
        // payer owes a third member for the same month is not this payment's business. A
        // shortfall is something dated inside the period added or changed since.
        var position = await GetPosition(transfer.GroupId, new Cutoff(through, utcOffsetMinutes), cancellationToken);

        var stillOwed = position?.Plan
            .Where(payment => payment.FromUserId == transfer.PayerId && payment.ToUserId == transfer.RecipientId && payment.Currency == transfer.Currency)
            .Sum(payment => payment.Amount) ?? 0m;

        return new SettlementCoverage(through, previous?.AddDays(1), stillOwed);
    }

    public async Task<UserGroupBalanceResponse?> GetPosition(Guid groupId, Cutoff? cutoff,
        CancellationToken cancellationToken = default)
    {
        var rows = await (await groups.GetGroupNetBalance(groupId, cutoff, cancellationToken))
            .ToArrayAsync(cancellationToken);

        // Every group has at least the caller, so no rows means it is not one of theirs.
        if (rows.Length == 0)
        {
            return null;
        }

        var positions = new List<UserGroupBalanceResponse>();
        foreach (var currency in rows.Select(row => row.Currency).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            positions.Add(await PositionForCurrency(groupId, currency, rows.Where(row =>
                string.Equals(row.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToArray(), cutoff, cancellationToken));
        }

        return new UserGroupBalanceResponse
        {
            NetBalances = positions.SelectMany(position => position.NetBalances).ToArray(),
            OwedToYou = positions.SelectMany(position => position.OwedToYou).ToArray(),
            YouOwed = positions.SelectMany(position => position.YouOwed).ToArray(),
            Plan = positions.SelectMany(position => position.Plan).ToArray()
        };
    }

    private async Task<UserGroupBalanceResponse> PositionForCurrency(Guid groupId, string currency,
        GroupNetBalance[] rows, Cutoff? cutoff, CancellationToken cancellationToken)
    {
        if (cutoff is null)
        {
            return await debtCalculator.GetUserBalance(rows);
        }

        var later = await LaterPayments([groupId], cutoff, cancellationToken);

        var period = await debtCalculator.GetUserBalanceThrough(rows, later[groupId].Where(payment =>
            string.Equals(payment.Currency, currency, StringComparison.OrdinalIgnoreCase)));

        // The latest later period anybody has since settled. Its plan may have routed this
        // one's debts through a third member, so what it leaves is the most this period can
        // still ask for; see IDebtCalculationService.CappedAt. Ends, since nothing is settled
        // through a day later than the latest one.
        var settledLater = await context.Set<Transfer>()
            .Where(transfer => transfer.GroupId == groupId && transfer.Currency == currency && transfer.CoversThrough > cutoff.Through)
            .MaxAsync(transfer => transfer.CoversThrough, cancellationToken);

        if (settledLater is not { } day)
        {
            return period;
        }

        var laterCutoff = cutoff with { Through = day };
        var closedRows = await (await groups.GetGroupNetBalance(groupId, laterCutoff, cancellationToken))
            .Where(row => row.Currency == currency).ToArrayAsync(cancellationToken);
        var closed = await PositionForCurrency(groupId, currency, closedRows, laterCutoff, cancellationToken);
        return debtCalculator.CappedAt(period, closed);
    }

    /// <summary>
    /// The settlements in these groups made for after the cutoff, oldest first, by group.
    /// </summary>
    /// <remarks>
    /// For after it means covering through a later day, or claiming no period and dated after
    /// the day ends. A settlement that says what it was for is taken at its word whatever its
    /// date: September's, paid on 9 October, is September's.
    /// </remarks>
    private async Task<ILookup<Guid, SettlementPayment>> LaterPayments(IReadOnlyCollection<Guid> groupIds,
        Cutoff cutoff, CancellationToken cancellationToken)
    {
        var through = cutoff.Through;
        var end = cutoff.End;

        var later = await context.Set<Transfer>()
            .Where(transfer => groupIds.Contains(transfer.GroupId) &&
                               (transfer.CoversThrough != null
                                   ? transfer.CoversThrough > through
                                   : transfer.DateTime >= end))
            .OrderBy(transfer => transfer.DateTime)
            .ThenBy(transfer => transfer.Id)
            .Select(transfer => new
            {
                GroupId = transfer.GroupId,
                transfer.UserId,
                RecipientId = transfer.Splits.Select(split => split.UserId).FirstOrDefault(),
                transfer.Currency,
                transfer.Amount
            })
            .ToListAsync(cancellationToken);

        return later.ToLookup(transfer => transfer.GroupId, transfer => new SettlementPayment
        {
            FromUserId = transfer.UserId,
            Currency = transfer.Currency,
            ToUserId = transfer.RecipientId,
            Amount = transfer.Amount
        });
    }

    /// <summary>
    /// Both halves of the cross-group plan: what the caller owes by person, and what they
    /// are owed by person, each largest first.
    /// </summary>
    /// <remarks>
    /// Per group first and then added up, which is the only order that gives an answer
    /// anybody can act on. Minimising across the union of every group would produce lines
    /// like "pay Sofia, who pays Daniel" between people who are not in a group together and
    /// have no reason to be moving money to each other.
    /// </remarks>
    private async Task<(IReadOnlyList<PersonSettlement> YouPay, IReadOnlyList<PersonSettlement> OwedToYou)>
        PlanSides(Cutoff? cutoff, CancellationToken cancellationToken)
    {
        var rows = await (await groups.GetAllGroupNetBalances(cutoff, cancellationToken))
            .ToListAsync(cancellationToken);

        var youPay = new Dictionary<(Guid UserId, string Currency), PersonBuilder>();
        var owedToYou = new Dictionary<(Guid UserId, string Currency), PersonBuilder>();

        foreach (var inGroup in rows.GroupBy(row => new { row.GroupId, row.GroupName }))
        {
            var balances = Balances(inGroup);

            // Nothing outstanding here at all. Worth skipping rather than minimising an
            // all-zero group, which produces no payments anyway.
            if (balances.TrueForAll(balance => balance.Balance == 0))
            {
                continue;
            }

            // Through a day, the group's position exactly as its own balances read it: the
            // repayments made for later, and any later period since settled, are its business.
            var position = cutoff is null
                ? await debtCalculator.GetUserBalance(balances)
                : await GetPosition(inGroup.Key.GroupId, cutoff, cancellationToken);

            if (position is null)
            {
                continue;
            }

            var guests = balances.Where(balance => balance.IsGuest).Select(balance => balance.UserId).ToHashSet();

            foreach (var debt in position.YouOwed)
            {
                Accumulate(youPay, debt, inGroup.Key.GroupId, inGroup.Key.GroupName, guests.Contains(debt.UserId));
            }

            foreach (var credit in position.OwedToYou)
            {
                Accumulate(owedToYou, credit, inGroup.Key.GroupId, inGroup.Key.GroupName, guests.Contains(credit.UserId));
            }
        }

        return (Finish(youPay), Finish(owedToYou));
    }

    private static List<GroupNetBalance> Balances(IEnumerable<GroupMemberBalance> rows) =>
    [
        .. rows.Select(row => new GroupNetBalance
        {
            UserId = row.UserId,
            Currency = row.Currency,
            UserName = row.UserName,
            AmountPaid = row.AmountPaid,
            AmountOwed = row.AmountOwed,
            Balance = row.Balance,
            IsGuest = row.IsGuest
        })
    ];

    private static void Accumulate(Dictionary<(Guid UserId, string Currency), PersonBuilder> side, DebtInfo debt,
        Guid groupId, string groupName, bool isGuest)
    {
        if (debt.Amount <= 0)
        {
            return;
        }

        var key = (debt.UserId, debt.Currency.ToUpperInvariant());
        if (!side.TryGetValue(key, out var person))
        {
            side[key] = person = new PersonBuilder(debt.UserName, isGuest);
        }

        person.Groups.Add(new GroupDebt(groupId, groupName, debt.Amount));
    }

    /// <summary>
    /// Largest person first, and within a person largest group first -- which is both how
    /// somebody reads the list and the order <see cref="Allocate"/> spends a
    /// payment in.
    /// </summary>
    private static IReadOnlyList<PersonSettlement> Finish(Dictionary<(Guid UserId, string Currency), PersonBuilder> side) =>
    [
        .. from entry in side
           let amount = entry.Value.Groups.Sum(@group => @group.Amount)
           orderby amount descending, entry.Value.Name
           select new PersonSettlement(
               entry.Key.UserId,
               entry.Value.Name,
               amount,
               [.. entry.Value.Groups.OrderByDescending(@group => @group.Amount).ThenBy(@group => @group.GroupName)],
               entry.Value.IsGuest) { Currency = entry.Key.Currency }
    ];

    /// <remarks>
    /// <see cref="IsGuest"/> is the same in every group the person spans, because a guest's
    /// stand-in belongs to exactly one group.
    /// </remarks>
    private sealed class PersonBuilder(string name, bool isGuest)
    {
        public string Name { get; } = name;

        public bool IsGuest { get; } = isGuest;

        public List<GroupDebt> Groups { get; } = [];
    }

    /// <summary>
    /// Spends one payment over the groups the debt spans, largest group first.
    /// </summary>
    /// <remarks>
    /// The caller does not choose, and that is the point of the screen: which group a
    /// payment lands in is bookkeeping, and the person handing over the money should not
    /// have to do it. Largest first clears whole groups soonest, so a partial payment
    /// leaves the fewest groups half-settled.
    /// <para>
    /// Anything beyond what is outstanding -- somebody rounding up -- goes onto the largest
    /// group. It has to land somewhere, and that is where an overpayment is least
    /// surprising to find.
    /// </para>
    /// </remarks>
    private static List<GroupDebt> Allocate(PersonSettlement person, decimal amount)
    {
        var allocations = new List<GroupDebt>(person.Groups.Count);
        var remaining = amount;

        // The plan already lists them largest first; sorted again so the rule does not
        // depend on the order a list arrived in.
        foreach (var @group in person.Groups.OrderByDescending(@group => @group.Amount))
        {
            if (remaining <= 0)
            {
                break;
            }

            var part = Math.Min(remaining, @group.Amount);
            allocations.Add(@group with
            {
                Amount = part
            });
            remaining -= part;
        }

        if (remaining > 0 && allocations.Count > 0)
        {
            allocations[0] = allocations[0] with
            {
                Amount = allocations[0].Amount + remaining
            };
        }

        return allocations;
    }

    private async Task<Dictionary<Guid, User>> MembersIn(IReadOnlyList<SettlementPayment> payments,
        CancellationToken cancellationToken)
    {
        var ids = payments
            .SelectMany(payment => new[] { payment.FromUserId, payment.ToUserId })
            .Distinct()
            .ToList();

        return await context.Set<User>()
            .Where(user => ids.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, cancellationToken);
    }
}

file static class CallersPosition
{
    extension(UserGroupBalanceResponse position)
    {
        /// <summary>
        /// Both directions of what the caller owes and is owed, as payments with them on one
        /// end of every one.
        /// </summary>
        /// <remarks>
        /// Both, because both are theirs to state. A creditor recording "they paid me" is
        /// somebody saying money arrived, which is exactly what the Settle button has always
        /// let them say; the direction on it exists for that reason. What nobody may state is
        /// a payment they were not party to, and there are none of those here.
        /// </remarks>
        internal IReadOnlyList<SettlementPayment> Payments(Guid callerId) =>
        [
            .. from debt in position.YouOwed
               select new SettlementPayment
               {
                   FromUserId = callerId,
                   Currency = debt.Currency,
                   ToUserId = debt.UserId,
                   ToUserName = debt.UserName,
                   Amount = debt.Amount
               },
            .. from credit in position.OwedToYou
               select new SettlementPayment
               {
                   FromUserId = credit.UserId,
                   Currency = credit.Currency,
                   FromUserName = credit.UserName,
                   ToUserId = callerId,
                   Amount = credit.Amount
               }
        ];
    }
}
