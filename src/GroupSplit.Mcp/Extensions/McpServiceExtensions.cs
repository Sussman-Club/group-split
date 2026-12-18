using GroupSplit.Shared;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Server;

public static class McpServiceExtensions
{
    public static IServiceCollection AddGroupSplitApiClients(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpContextAccessor();
#pragma warning disable EXTEXP0001 // Never retry token exchange or financial writes automatically.
        services.AddHttpClient("exchange").RemoveAllResilienceHandlers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        // Files a user attached in the conversation. Public addresses only, no redirects.
        services.AddHttpClient(ReceiptFiles.ClientName, client => client.Timeout = TimeSpan.FromSeconds(60))
            .RemoveAllResilienceHandlers()
            .ConfigurePrimaryHttpMessageHandler(ReceiptFiles.Handler);
        services.AddMemoryCache();
        services.AddTransient<ApiTokenExchangeHandler>();
        var apiClient = services.AddHttpClient("api", client =>
            {
                client.BaseAddress = new Uri(configuration["Mcp:ApiBaseAddress"] ?? "https+http://api/");
                // The API gives a receipt reading two minutes; HttpClient's 100-second default would drop it.
                client.Timeout = TimeSpan.FromMinutes(3);
            })
            .RemoveAllResilienceHandlers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler<ApiTokenExchangeHandler>();
        apiClient.AddTypedClient<GroupsClient>();
        apiClient.AddTypedClient<UsersClient>();
        apiClient.AddTypedClient<CategoriesClient>();
        apiClient.AddTypedClient<TagsClient>();
        apiClient.AddTypedClient<InvitationsClient>();
        apiClient.AddTypedClient<TransactionsClient>();
        apiClient.AddTypedClient<SplitRulesClient>();
        apiClient.AddTypedClient<BankConnectionsClient>();
        apiClient.AddTypedClient<InboxClient>();
        apiClient.AddTypedClient<ReceiptsClient>();
        apiClient.AddTypedClient<MerchantsClient>();
        apiClient.AddTypedClient<Support_reportsClient>();
        apiClient.AddTypedClient<Settlement_requestsClient>();
        apiClient.AddTypedClient<Recurring_expensesClient>();
#pragma warning restore EXTEXP0001
        return services;
    }

    public static IServiceCollection AddGroupSplitMcpTools(this IServiceCollection services)
    {
        var mcp = services.AddMcpServer().WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .AddAuthorizationFilters()
            .WithRequestFilters(filters => filters.AddCallToolFilter(ApiRefusals.Filter).AddCallToolFilter(AppLinks.Filter))
            .WithTools<GroupTools>()
            .WithTools<AccountTools>()
            .WithTools<CategoryTools>()
            .WithTools<TagTools>()
            .WithTools<InvitationTools>()
            .WithTools<TransactionTools>()
            .WithTools<RecurringExpenseTools>()
            .WithTools<SplitRuleTools>()
            .WithTools<BankConnectionTools>()
            .WithTools<BankTransactionTools>()
            .WithTools<ReceiptTools>()
            .WithTools<ReviewTools>()
            .WithTools<SettlementTools>()
            .WithTools<MerchantTools>()
            .WithTools<SupportTools>()
            .WithTools<StaffTools>()
            .WithTools<GroupInvitationTools>();
#pragma warning disable MCPEXP005 // Skills over MCP is experimental in the SDK.
        mcp.WithSkillsFromSubdirectories(Path.Combine(AppContext.BaseDirectory, "Skills"));
#pragma warning restore MCPEXP005
        services.PostConfigure<McpServerOptions>(options =>
        {
            foreach (var tool in options.ToolCollection ?? [])
            {
                tool.ProtocolTool.InputSchema = ToolSchemas.WithoutNullDefaults(tool.ProtocolTool.InputSchema);
            }
        });
        return services;
    }
}
