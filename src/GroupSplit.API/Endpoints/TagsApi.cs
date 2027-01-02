using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.API.Endpoints;

/// <summary>
/// The labels a group's expenses carry beside their category (#565). Returned whole: a
/// group keeps a handful, and they feed a picker.
/// </summary>
public static class TagsApi
{
    extension(IEndpointRouteBuilder routes)
    {
        public RouteGroupBuilder MapTagsApi()
        {
            var group = routes.MapGroup("/tags")
                .RequireAuthorization()
                .ProducesStandardProblems();

            group.WithTags("Tags");

            group.MapGet(string.Empty, async (Guid? groupId, ITagService tags, CancellationToken ct) =>
                    Results.Ok(await tags.List(groupId).SelectDto().ToListAsync(ct)))
                .WithName("GetTags")
                .Produces<List<GroupTagResponse>>();

            group.MapPost(string.Empty, async (CreateTagRequest request, ITagService tags, CancellationToken ct) =>
                {
                    var created = await tags.Create(request, ct);
                    return Results.Ok(await Answer(tags, created.Id, ct));
                })
                .WithName("CreateTag")
                .Produces<GroupTagResponse>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);

            group.MapPut("/{id:guid}", async (Guid id, UpdateTagRequest request, ITagService tags, CancellationToken ct) =>
                {
                    var renamed = await tags.Rename(id, request, ct);
                    return Results.Ok(await Answer(tags, renamed.Id, ct));
                })
                .WithName("UpdateTag")
                .Produces<GroupTagResponse>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);

            group.MapDelete("/{id:guid}", async (Guid id, ITagService tags, CancellationToken ct) =>
                {
                    await tags.Delete(id, ct);
                    return Results.NoContent();
                })
                .WithName("DeleteTag")
                .Produces(StatusCodes.Status204NoContent)
                .ProducesProblem(StatusCodes.Status404NotFound);

            return group;
        }
    }

    private static Task<GroupTagResponse> Answer(ITagService tags, Guid id, CancellationToken ct) =>
        tags.List(null).Where(tag => tag.Id == id).SelectDto().FirstAsync(ct);

    extension(IQueryable<Tag> tags)
    {
        internal IQueryable<GroupTagResponse> SelectDto() =>
            from tag in tags
            orderby tag.Name
            select new GroupTagResponse(tag.Id, tag.GroupId, tag.Name, tag.Transactions.Count);
    }
}
