using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace GroupSplit.API.Test;

/// <summary>
/// The sign-up funnel against a small data set counted by hand (#590).
/// </summary>
public class SignUpFunnelServiceTest
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2027, 4, 15, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Two weeks of sign-ups. Ana creates a group, invites by guest link and join link, links
    /// a bank and records in her first two windows. Ben joins her group, uploads a receipt and
    /// records in his third window. Cy records only between windows. Dee creates a group
    /// nobody joins, too recently for her third window to have ended. Old signed up before
    /// the range and joins Ana's group; a staff account and a stand-in in the range are left
    /// out.
    /// </summary>
    [Fact]
    public async Task The_funnel_and_retention_match_a_hand_count()
    {
        var (funnel, db) = Funnel();
        var ana = Account(db, new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.Zero));
        var ben = Account(db, new DateTimeOffset(2027, 1, 6, 9, 0, 0, TimeSpan.Zero));
        var cy = Account(db, new DateTimeOffset(2027, 1, 12, 9, 0, 0, TimeSpan.Zero));
        var dee = Account(db, new DateTimeOffset(2027, 1, 16, 9, 0, 0, TimeSpan.Zero));
        var old = Account(db, new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var staffer = Account(db, new DateTimeOffset(2027, 1, 5, 9, 0, 0, TimeSpan.Zero));
        db.Add(new StaffMember { UserId = staffer.Id });
        db.Add(new Data.Entities.User { Kind = UserKind.StandIn, FirstName = "Guest", CreatedAt = new DateTimeOffset(2027, 1, 5, 9, 0, 0, TimeSpan.Zero) });

        foreach (var user in new[] { ana, ben, cy, dee, old, staffer })
        {
            Join(db, user.Id, user, user.CreatedAt);
        }

        var trip = Group(db, "Trip");
        Join(db, trip, ana, ana.CreatedAt.AddHours(1));
        Join(db, trip, ben, ben.CreatedAt.AddDays(1));
        Join(db, trip, old, new DateTimeOffset(2027, 1, 8, 9, 0, 0, TimeSpan.Zero));
        var flat = Group(db, "Flat");
        Join(db, flat, dee, dee.CreatedAt.AddHours(1));
        var staffGroup = Group(db, "Staff");
        Join(db, staffGroup, staffer, staffer.CreatedAt.AddHours(1));

        db.Add(new GroupGuest
        {
            GroupId = trip,
            Name = "Mia",
            ParticipantUserId = Guid.NewGuid(),
            AddedAt = ana.CreatedAt.AddHours(2),
            LinkIssuedAt = ana.CreatedAt.AddHours(2),
            LinkIssuedByUserId = ana.Id
        });
        db.Add(new GroupJoinLink
        {
            GroupId = trip,
            Token = "trip-link",
            CreatedByUserId = ana.Id,
            CreatedAt = ana.CreatedAt.AddHours(2),
            ExpiresAt = ana.CreatedAt.AddDays(14)
        });
        db.Add(new BankConnection
        {
            UserId = ana.Id,
            Provider = "plaid",
            ProviderItemId = "item",
            InstitutionName = "Bank",
            AccessTokenCiphertext = "secret",
            LinkedAt = ana.CreatedAt.AddDays(1)
        });
        db.Add(new ReceiptAttachment
        {
            UploadedByUserId = ben.Id,
            ObjectKey = "receipt",
            FileName = "receipt.jpg",
            ContentType = "image/jpeg",
            UploadedAt = ben.CreatedAt.AddDays(2)
        });

        Entered(db, ana, trip, days: 5);
        Entered(db, ana, trip, days: 25);
        Entered(db, ana, trip, days: 55);
        Entered(db, ben, trip, days: 85);
        Entered(db, cy, cy.Id, days: 40);
        Entered(db, staffer, staffGroup, days: 25);
        await db.SaveChangesAsync(Ct);

        var result = await funnel.Get(new DateOnly(2027, 1, 4), new DateOnly(2027, 1, 17), Ct);

        Assert.Equal(4, result.SignedUp);
        Assert.Equal(2, result.CreatedGroup);
        Assert.Equal(1, result.SentInvitation);
        Assert.Equal(2, result.InvitationsSent);
        Assert.Equal(2, result.PeopleJoined);
        Assert.Equal(2, result.InSharedGroup);
        Assert.Equal(1, result.ConnectedBank);
        Assert.Equal(1, result.UploadedReceipt);
        Assert.Equal(
            [
                new SignUpWeek(new DateOnly(2027, 1, 4), 2, new(2, 1), new(2, 1), new(2, 1)),
                new SignUpWeek(new DateOnly(2027, 1, 11), 2, new(2, 0), new(2, 0), new(1, 0))
            ],
            result.Weeks);
    }

    [Fact]
    public async Task A_range_that_ends_before_it_starts_is_refused()
    {
        var (funnel, _) = Funnel();

        await Assert.ThrowsAsync<ValidationException>(() =>
            funnel.Get(new DateOnly(2027, 1, 17), new DateOnly(2027, 1, 4), Ct));
    }

    private static (SignUpFunnelService Funnel, AppDbContext Db) Funnel()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        services.AddScoped<SignUpFunnelService>();
        var scope = services.BuildServiceProvider().CreateScope();
        return (scope.ServiceProvider.GetRequiredService<SignUpFunnelService>(),
            scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static Data.Entities.User Account(AppDbContext db, DateTimeOffset createdAt)
    {
        var user = new Data.Entities.User { Kind = UserKind.Account, FirstName = "Someone", CreatedAt = createdAt };
        db.Add(user);
        return user;
    }

    private static Guid Group(AppDbContext db, string name)
    {
        var group = new Data.Entities.Group { Name = name };
        db.Add(group);
        return group.Id;
    }

    private static void Join(AppDbContext db, Guid groupId, Data.Entities.User user, DateTimeOffset at)
    {
        if (groupId == user.Id)
        {
            db.Add(new Data.Entities.Group { Id = user.Id, Name = "Personal" });
        }

        db.Add(new GroupMembership { GroupId = groupId, UserId = user.Id, JoinedAt = at });
    }

    private static void Entered(AppDbContext db, Data.Entities.User user, Guid groupId, int days) =>
        db.Add(new Expense
        {
            UserId = user.Id,
            EnteredById = user.Id,
            GroupId = groupId,
            Source = TransactionSource.Manual,
            Amount = 10,
            DateTime = user.CreatedAt.AddDays(days),
            EnteredAt = user.CreatedAt.AddDays(days),
            Name = "Lunch"
        });
}
