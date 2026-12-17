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
