using System.ComponentModel;
using GroupSplit.Shared;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

/// <summary>
/// A group's tags (#565): labels beside an expense's category, such as a trip or "tax
/// deductible", that never change how it splits.
/// </summary>
[McpServerToolType]
public sealed class TagTools
{
    [McpServerTool(Name = "list_tags", ReadOnly = true), Description("List the tags of your groups, or of one group, with how many expenses carry each. Tags label expenses across categories (a trip, a wedding) and never change a split.")]
    public static Task<ICollection<GroupTagResponse>> ListTags(TagsClient client, Guid? groupId = null, CancellationToken ct = default) =>
        client.GetTagsAsync(groupId, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "create_tag", ReadOnly = false, Destructive = false, Idempotent = false), Description("Create a tag in a group you belong to.")]
    public static Task<GroupTagResponse> CreateTag(TagsClient client, Guid groupId, string name, CancellationToken ct = default) =>
        client.CreateTagAsync(new CreateTagRequest { GroupId = groupId, Name = name }, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "rename_tag", ReadOnly = false, Destructive = false, Idempotent = true), Description("Rename a tag; its expenses keep it.")]
    public static Task<GroupTagResponse> RenameTag(TagsClient client, Guid tagId, string name, CancellationToken ct = default) =>
        client.UpdateTagAsync(tagId, new UpdateTagRequest { Name = name }, ct);

    [Authorize(Policy = "mcp:write")]
    [McpServerTool(Name = "delete_tag", ReadOnly = false, Destructive = true, Idempotent = false), Description("Delete a tag after the user confirms. It comes off its expenses; the expenses, their categories and splits stay as they are.")]
    public static async Task DeleteTag(TagsClient client, Guid tagId, CancellationToken ct = default) =>
        await client.DeleteTagAsync(tagId, ct);
}
