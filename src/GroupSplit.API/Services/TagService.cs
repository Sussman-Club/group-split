using GroupSplit.API.Errors;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GroupSplit.API.Services;

public interface ITagService
{
    /// <summary>The tags of the caller's groups, or of one of them.</summary>
    IQueryable<Tag> List(Guid? groupId);

    Task<Tag> Create(CreateTagRequest request, CancellationToken ct = default);
    Task<Tag> Rename(Guid id, UpdateTagRequest request, CancellationToken ct = default);

    /// <summary>Deletes a tag. Its expenses lose it and are otherwise left as they were.</summary>
    Task Delete(Guid id, CancellationToken ct = default);
}

/// <summary>
/// The labels a group's expenses carry beside their category (#565). Managed the way
/// categories are, and with none of their weight: a tag has no rule, is never archived and
/// can always be deleted, since it is only ever read back.
/// </summary>
public class TagService(ICurrentUser userContext, AppDbContext dbContext) : ITagService
{
    public IQueryable<Tag> List(Guid? groupId)
    {
        var groups = dbContext.Entry(userContext.User).Collection(u => u.Groups).Query();

        return from tag in dbContext.Set<Tag>()
               where groups.Any(@group => @group.Id == tag.Group.Id)
                     && (groupId == null || tag.Group.Id == groupId)
               select tag;
    }

    public async Task<Tag> Create(CreateTagRequest request, CancellationToken ct = default)
    {
        var group = await dbContext.Entry(userContext.User).Collection(u => u.Groups).Query()
                        .FirstOrDefaultAsync(@group => @group.Id == request.GroupId, ct)
                    ?? throw new NotFoundException(ErrorCodes.GroupNotFound, "Group was not found.");

        var name = request.Name.Trim();
        await RefuseDuplicateName(group.Id, name, null, ct);

        var tag = new Tag { Group = group, Name = name };
        dbContext.Add(tag);
        await SaveNamed(name, ct);

        return tag;
    }

    public async Task<Tag> Rename(Guid id, UpdateTagRequest request, CancellationToken ct = default)
    {
        var tag = await Existing(id, ct);
        var name = request.Name.Trim();

        await RefuseDuplicateName(tag.Group.Id, name, id, ct);
        tag.Name = name;
        await SaveNamed(name, ct);

        return tag;
    }

    public async Task Delete(Guid id, CancellationToken ct = default)
    {
        var tag = await Existing(id, ct);

        // The links cascade in the database. Loaded here so the in-memory provider the tests
        // use removes them as well.
        await dbContext.Entry(tag).Collection(t => t.Transactions).LoadAsync(ct);
        dbContext.Remove(tag);
        await dbContext.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The tags an expense in <paramref name="groupId"/> is to carry, from the ids a request
    /// named. An id that is not one of that group's tags is refused as not found, or left out
    /// with <paramref name="skipMissing"/>: a repeating expense outlives the tags it was given,
    /// and one deleted since is no reason to stop recording the rent.
    /// </summary>
    internal static async Task<List<Tag>> ForExpense(AppDbContext dbContext, Guid groupId, IReadOnlyList<Guid> ids,
        CancellationToken ct = default, bool skipMissing = false)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var tags = await dbContext.Set<Tag>()
            .Where(tag => tag.GroupId == groupId && wanted.Contains(tag.Id))
            .ToListAsync(ct);

        return skipMissing || tags.Count == wanted.Count
            ? tags
            : throw new NotFoundException(ErrorCodes.TagNotFound, "Tag not found.");
    }

    // A tag in somebody else's group answers as a missing one does.
    private async Task<Tag> Existing(Guid id, CancellationToken ct) =>
        await List(null).Include(tag => tag.Group).FirstOrDefaultAsync(tag => tag.Id == id, ct)
        ?? throw new NotFoundException(ErrorCodes.TagNotFound, "Tag not found.");

    /// <summary>
    /// Tags are picked by name, so two that differ only in case would be two nobody can tell
    /// apart. Checked here to say which name; the unique index settles a race.
    /// </summary>
    private async Task RefuseDuplicateName(Guid groupId, string name, Guid? excluding, CancellationToken ct)
    {
        var taken = await dbContext.Set<Tag>().AnyAsync(tag =>
            tag.GroupId == groupId && tag.Id != excluding && tag.Name.ToLower() == name.ToLower(), ct);

        if (taken)
        {
            throw NameTaken(name);
        }
    }

    private async Task SaveNamed(string name, CancellationToken ct)
    {
        try
        {
            await dbContext.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "IX_Tag_GroupId_Name"
            })
        {
            dbContext.StartOver(userContext.User);

            throw NameTaken(name);
        }
    }

    private static ConflictException NameTaken(string name) =>
        new(ErrorCodes.TagNameTaken, $"This group already has a tag called \"{name}\".");
}
