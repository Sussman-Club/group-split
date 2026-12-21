using GroupSplit.Data;
using GroupSplit.API.Errors;
using GroupSplit.Shared.Errors;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using GroupSplit.API.Services.Banking;

namespace GroupSplit.API.Services;

public interface IAccountService
{
    /// <summary>
    /// Deletes one account, reporting the groups that block it.
    /// </summary>
    /// <returns>
    /// The groups where that account's balance is not settled. Empty when the account
    /// was deleted; nothing is changed when it is not.
    /// </returns>
    /// <remarks>
    /// Deletes whichever account it is handed and asks nothing about who is asking:
    /// deciding that is the caller's job. <c>DELETE /users/me</c> passes the
    /// authenticated user's own id, which is what keeps it self-service.
    /// </remarks>
    Task<IReadOnlyList<OutstandingBalance>> DeleteAccount(Guid userId,
        CancellationToken cancellationToken = default);
}

public sealed class AccountService(
    IGroupService groups,
    ILoginDeletion logins,
    IBankConnectionService banks,
    IReceiptFiles receiptFiles,
    IAccountDataGuard accountData,
    TimeProvider clock,
    AppDbContext context,
    ILogger<AccountService> logger) : IAccountService
{
    /// <summary>
    /// How long the request waits for Keycloak before leaving the login to the sweep. Short,
    /// because somebody is watching a button, and because nothing is lost by giving up: the
    /// account is already deleted and the login deletion is written down.
    /// </summary>
    internal static readonly TimeSpan LoginDeletionWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The account is anonymised rather than erased. Its transactions and settlements are
    /// half of somebody else's history -- one member's expense is what every other
    /// member's share was calculated from -- so deleting the rows would silently rewrite
    /// the ledger for people who did not ask for it. What goes is everything that
    /// identifies the person: their name, their address, and their login, which is deleted
    /// from Keycloak along with every session it holds. See <c>docs/keycloak.md</c>, "Deleting an account".
    /// </summary>
    public async Task<IReadOnlyList<OutstandingBalance>> DeleteAccount(Guid userId,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await accountData.Acquire(userId, allowDeleted: true, ct: cancellationToken);
        var user = await context.Set<User>()
                       .FirstOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken)
                   ?? throw new NotFoundException(ErrorCodes.AccountNotFound, $"No account with id {userId}.");
        await context.Entry(user).ReloadAsync(cancellationToken);

        // Already done, login deletion included: that was written down the first time and is
        // the sweep's to finish. Only reachable now that a caller can name an account rather
        // than be one -- a deleted account cannot sign in to ask twice.
        if (user.Kind == UserKind.Deleted)
        {
            return [];
        }

        await context.Entry(user).Collection(entity => entity.Groups)
            .LoadAsync(cancellationToken);

        // Not their personal group. It holds only their own records, so it has no balance
        // to block anything and nobody to leave it to; it stays with the account's
        // tombstone, the way what they paid in a shared group does.
        var sharedGroups = user.Groups.Where(group => !group.IsPersonalOf(user.Id)).ToList();

        // Every group is checked before any of them is touched. Settling up first is the
        // same rule that already governs leaving a single group, and applying it group by
        // group as we went would leave an account half-deleted on the first debt found:
        // out of the groups already processed, still in the rest.
        var outstanding = new List<OutstandingBalance>();

        foreach (var group in sharedGroups)
        {
            // Scoped to this account, not to whoever is calling. The caller need not share
            // the group -- and when they do not, the caller-scoped query would return no
            // rows, which is indistinguishable from a settled balance.
            var balance = await (await groups.GetGroupNetBalanceFor(group.Id, user.Id, cancellationToken))
                .Where(netBalance => netBalance.UserId == user.Id)
                .Select(netBalance => netBalance.Balance)
                .FirstOrDefaultAsync(cancellationToken);

            if (balance is not 0)
            {
                outstanding.Add(new OutstandingBalance(group.Id, group.Name, balance));
            }
        }

        if (outstanding.Count > 0)
        {
            return outstanding;
        }

        // Complete fallible provider work before closing memberships or anonymising. A failure
        // leaves the account usable so the person can retry; already unlinked banks stay gone.
        await banks.UnlinkForAccount(userId, cancellationToken);

        var personalFiles = await context.Set<ReceiptAttachment>()
            .Where(file => file.Expense != null && file.Expense.GroupId == userId || file.Receipt != null && file.Receipt.OwnerUserId == userId && file.Receipt.ExpenseId == null)
            .ToListAsync(cancellationToken);
        receiptFiles.Enqueue(personalFiles.Select(file => file.ObjectKey));
        context.RemoveRange(personalFiles);
        context.RemoveRange(await context.Set<Receipt>().Where(r => r.OwnerUserId == userId && r.ExpenseId == null).ToListAsync(cancellationToken));

        foreach (var group in sharedGroups)
        {
            await groups.DetachMember(group, user, LeftReason.AccountDeleted, user.Id, cancellationToken);
        }

        // Nothing to do about invitations sent *to* them: an invitation names a person the
        // group made up and holds a stand-in of its own, and claiming one is what attaches a
        // real account to it -- which deletes both. So no pending invitation can name this
        // account, and there is no address left for one to match. The invitations they
        // *sent* keep pointing at them until the reference is cleared, which is the FK's own
        // doing.

        // The login is deleted from Keycloak, and that is another system: it cannot be part of
        // the save below, so what is owed to it is. The identity row stays, as a tombstone --
        // UserProvisioner refuses a sign-in that finds it on a deleted account, which covers
        // the moments before Keycloak catches up and any token issued before it did.
        await context.Entry(user).Reference(entity => entity.Identity)
            .LoadAsync(cancellationToken);

        // Absent for a stand-in a group named, which has no login to delete.
        var pending = user.Identity is { } identity
            ? new PendingLoginDeletion { IdentityId = identity.IdentityId, RequestedAt = clock.GetUtcNow() }
            : null;

        if (pending is not null)
        {
            context.Add(pending);
        }

        user.FirstName = null;
        user.LastName = null;
        user.PreferredLanguage = null;
        user.Onboarding.GroupId = null;
        user.Onboarding.ChecklistDismissed = false;
        user.Onboarding.ExpenseDismissed = false;
        user.Onboarding.BankDismissed = false;
        user.Email = null;
        user.Kind = UserKind.Deleted;
        context.RemoveRange(await context.Set<PushDevice>()
            .Where(device => device.UserId == user.Id).ToListAsync(cancellationToken));
        context.RemoveRange(await context.Set<Notification>()
            .Where(notification => notification.UserId == user.Id).ToListAsync(cancellationToken));
        // So nothing forwarded to the old address lands anywhere.
        context.RemoveRange(await context.Set<ReceiptForwardingAddress>()
            .Where(address => address.UserId == user.Id).ToListAsync(cancellationToken));

        context.RemoveRange(await context.Set<StaffSavedView>().Where(v => v.UserId == user.Id).ToListAsync(cancellationToken));
        // Support conversations can contain free-form personal data, including in replies
        // from staff. Scrub the entire conversation for this reporter and messages authored
        // by this account on other tickets, while keeping operational history intact.
        var reportedTickets = await context.Set<SupportTicket>().Where(t => t.ReporterUserId == user.Id).ToListAsync(cancellationToken);
        var reportedIds = reportedTickets.Select(t => t.Id).ToArray();
        foreach (var ticket in reportedTickets)
        {
            ticket.Title = "Deleted account report";
            ticket.Description = "Content removed after account deletion.";
            ticket.ReproductionSteps = null;
            ticket.Platform = ticket.OperatingSystemVersion = ticket.BrowserVersion = ticket.AppVersion = null;
            ticket.DiagnosticsConsent = false;
        }
        var messages = await context.Set<SupportTicketMessage>()
            .Where(m => reportedIds.Contains(m.TicketId) || m.AuthorUserId == user.Id).ToListAsync(cancellationToken);
        foreach (var message in messages)
        {
            message.Body = "Content removed after account deletion.";
        }

        var staffMembership = await context.Set<StaffMember>().SingleOrDefaultAsync(s => s.UserId == user.Id, cancellationToken);
        if (staffMembership is not null)
        {
            staffMembership.Active = false;
        }

        // One save for the whole thing, so a failure part way through leaves the account
        // as it was rather than stranded between states -- and the login deletion is never
        // owed without the account having gone, or the other way round.
        await context.SaveChangesAsync(cancellationToken);

        await receiptFiles.DeleteAsync(personalFiles.Select(file => file.ObjectKey),
            "Could not delete personal receipt after account deletion.", cancellationToken);

        if (pending is not null)
        {
            await DeleteLoginNow(pending, cancellationToken);
        }

        return outstanding;
    }

    /// <summary>
    /// The first attempt, inside the request, so that in the ordinary case the login is gone
    /// -- and its sessions with it -- by the time the person is told their account is.
    /// Bounded, and never a failure of the request: the account is deleted whatever happens
    /// here, and anything left over is the sweep's.
    /// </summary>
    private async Task DeleteLoginNow(PendingLoginDeletion pending, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(LoginDeletionWait);

        try
        {
            await logins.TryDeleteAsync(pending.Id, wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Keycloak did not answer within {Wait} when deleting the login {IdentityId}. The account is "
                + "deleted and its sign-in is refused; deleting the login will be retried.",
                LoginDeletionWait, pending.IdentityId);
        }
    }
}
