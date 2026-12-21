using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Authorization;

/// <summary>
/// Settling up locks every member of the group, so that the two ends of a debt pressing
/// Settle Up together do not both pay it. Those locks hold up the members' other writes
/// while they are held, so somebody outside the group must be turned away first.
/// </summary>
public class StrangerLockTest(ApiTestFixture fixture) : ApiUnitTest(fixture)
{
    private readonly RecordingGuard _guard = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.AddSingleton<IAccountDataGuard>(_guard);

    [Fact]
    public async Task Settling_up_a_group_I_am_not_in_locks_nobody()
    {
        Guid groupId;
        await using (var scope = ServiceProvider.CreateAsyncScope())
        {
            await InitializeCurrentUser(scope.ServiceProvider);
            var group = await scope.ServiceProvider.GetRequiredService<IGroupService>()
                .CreateGroup(new CreateGroupRequest { Name = "Somebody else's flat" }, Ct);
            groupId = group.Id;
        }

        var refusal = await Assert.ThrowsAsync<NotFoundException>(() =>
            GetService<ISettlementService>().SettleUp(groupId, new SettleUpRequest(), Ct));

        Assert.Equal(ErrorCodes.GroupNotFound, refusal.Code);
        Assert.Empty(_guard.Locked);
    }

    /// <summary>Somebody else's account, in a group of their own the caller is not in.</summary>
    private async Task<(Guid GroupId, Guid OwnerId)> SomebodyElsesGroup()
    {
        await using var scope = ServiceProvider.CreateAsyncScope();
        await InitializeCurrentUser(scope.ServiceProvider);
        var group = await scope.ServiceProvider.GetRequiredService<IGroupService>()
            .CreateGroup(new CreateGroupRequest { Name = "Somebody else's flat" }, Ct);
        return (group.Id, scope.ServiceProvider.GetRequiredService<ICurrentUser>().User.Id);
    }

    /// <summary>
    /// Settling with one member and recording a repayment took both ends' locks before the
    /// group was looked up, so naming a stranger's group and id held up that person's
    /// writes until the 404 came back (#456).
    /// </summary>
    [Fact]
    public async Task Settling_with_somebody_in_a_group_I_am_not_in_locks_nobody_else()
    {
        var (groupId, ownerId) = await SomebodyElsesGroup();

        await Assert.ThrowsAsync<NotFoundException>(() => GetService<ISettlementService>()
            .Settle(groupId, new SettleRequest { UserId = ownerId, Amount = 1m }, Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => GetService<ISettlementService>()
            .RecordRepayment(groupId, new RecordRepaymentRequest { FromUserId = ownerId, ToUserId = Guid.NewGuid(), Amount = 1m }, Ct));

        Assert.DoesNotContain(ownerId, _guard.Locked);
    }

    [Fact]
    public async Task A_repayment_naming_somebody_outside_my_group_locks_only_those_in_it()
    {
        var (_, strangerId) = await SomebodyElsesGroup();
        var mine = await GetService<IGroupService>().CreateGroup(new CreateGroupRequest { Name = "Mine" }, Ct);
        var me = GetService<ICurrentUser>().User.Id;

        var refusal = await Assert.ThrowsAsync<NotFoundException>(() => GetService<ISettlementService>()
            .RecordRepayment(mine.Id, new RecordRepaymentRequest { FromUserId = me, ToUserId = strangerId, Amount = 1m }, Ct));

        Assert.Equal(ErrorCodes.UserNotFound, refusal.Code);
        Assert.DoesNotContain(strangerId, _guard.Locked);
    }

    [Fact]
    public async Task Settling_with_somebody_I_share_no_group_with_locks_nobody_else()
    {
        var (_, strangerId) = await SomebodyElsesGroup();

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => GetService<ISettlementService>()
            .SettleWithPerson(new SettleWithPersonRequest { UserId = strangerId, Amount = 1m, Direction = SettlementDirection.YouPaidThem }, Ct));

        Assert.Equal(ErrorCodes.SettlementNothingToSettle, refusal.Code);
        Assert.DoesNotContain(strangerId, _guard.Locked);
    }

    private sealed class RecordingGuard : IAccountDataGuard
    {
        public List<Guid> Locked { get; } = [];

        public Task<IAsyncDisposable> Acquire(Guid userId, bool allowDeleted = false, CancellationToken ct = default)
        {
            Locked.Add(userId);
            return Task.FromResult<IAsyncDisposable>(new Nothing());
        }

        public Task<IAsyncDisposable> Acquire(Guid userId, IEnumerable<Guid> others, CancellationToken ct = default)
        {
            Locked.Add(userId);
            Locked.AddRange(others);
            return Task.FromResult<IAsyncDisposable>(new Nothing());
        }

        private sealed class Nothing : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
