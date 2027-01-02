using GroupSplit.API.Errors;
using GroupSplit.API.Services;
using GroupSplit.Shared;

namespace GroupSplit.API.Endpoints;

/// <summary>
/// Fixed monthly contributions toward a group's spending (#524). See
/// <see cref="IContributionAgreementService"/>.
/// </summary>
public static class ContributionAgreementsApi
{
    extension(IEndpointRouteBuilder routes)
    {
        public RouteGroupBuilder MapContributionAgreementsApi()
        {
            var group = routes.MapGroup("/contribution-agreements")
                .RequireAuthorization()
                .ProducesStandardProblems();

            group.WithTags("Contribution agreements");

            group.MapListContributionAgreements();
            group.MapCreateContributionAgreement();
            group.MapUpdateContributionAgreement();
            group.MapDeleteContributionAgreement();

            return group;
        }
    }

    extension(RouteGroupBuilder group)
    {
        private RouteHandlerBuilder MapListContributionAgreements()
        {
            return group.MapGet(string.Empty, async (
                    Guid groupId,
                    IContributionAgreementService agreements,
                    CancellationToken ct) => Results.Ok(await agreements.InGroup(groupId, ct)))
                .WithName("GetContributionAgreements")
                .Produces<List<ContributionAgreementResponse>>()
                .ProducesProblem(StatusCodes.Status404NotFound);
        }

        private RouteHandlerBuilder MapCreateContributionAgreement()
        {
            return group.MapPost(string.Empty, async (
                    ContributionAgreementRequest request,
                    IContributionAgreementService agreements,
                    CancellationToken ct) => Results.Ok(await agreements.Create(request, ct)))
                .WithName("CreateContributionAgreement")
                .Produces<ContributionAgreementResponse>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }

        private RouteHandlerBuilder MapUpdateContributionAgreement()
        {
            return group.MapPut("/{id:guid}", async (
                    Guid id,
                    ContributionAgreementRequest request,
                    IContributionAgreementService agreements,
                    CancellationToken ct) => Results.Ok(await agreements.Update(id, request, ct)))
                .WithName("UpdateContributionAgreement")
                .Produces<ContributionAgreementResponse>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }

        private RouteHandlerBuilder MapDeleteContributionAgreement()
        {
            return group.MapDelete("/{id:guid}", async (
                    Guid id,
                    IContributionAgreementService agreements,
                    CancellationToken ct) =>
                {
                    await agreements.Delete(id, ct);
                    return Results.NoContent();
                })
                .WithName("DeleteContributionAgreement")
                .Produces(StatusCodes.Status204NoContent)
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }
    }
}
