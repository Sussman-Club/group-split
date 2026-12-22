using GroupSplit.API.Services;
using GroupSplit.API.Extensions;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.DataSources;
using GroupSplit.Seeder.Options;
using GroupSplit.Seeder.Seeders;
using GroupSplit.Seeder.Seeders.DTOs;
using Microsoft.Extensions.Options;

namespace GroupSplit.Seeder.Orchestration;

public static class Extensions
{
    extension(IServiceCollection services)
    {
        public SeederRunnerBuilder AddSeederRunner()
        {
            var seederBuilder = new SeederRunnerBuilder(services);

            services.AddHostedService<SeederRunner>(sp => seederBuilder.Build(sp));

            return seederBuilder;
        }
    }

    extension(SeederRunnerBuilder builder)
    {
        public SeederRunnerBuilder AddSeeders()
        {
            // Data sources
            builder.Services.AddSeedDataSources();

            // App seeders
            builder.AddSeeder<GroupSeeder>();
            builder.AddSeeder<UserSeeder>();
            builder.AddSeeder<CurrencyDemoMembershipSeeder>();

            // The shops, before anything that points at one. Both the expenses and the bank
            // rows name them and those two run together, so the row has to already exist.
            builder.AddSeeder<MerchantSeeder>();
            builder.Services.AddSplitRuleServices();

            // The transaction seeder divides through the same code the API does, so a
            // developer's seeded balances are ones the app could have produced. Scoped,
            // like the API registers it, because it writes through the DbContext.
            builder.Services.AddScoped<IExpenseSplitter, ExpenseSplitter>();

            // Who a group may divide an expense between, which the splitter asks: its
            // members, and the people it has invited and is still waiting on -- and, behind
            // it, how a rule changes when one of them leaves, which is by opening a new
            // version rather than editing the one it is on.
            builder.Services.AddScoped<ISplitRuleRevisions, SplitRuleRevisions>();
            builder.Services.AddScoped<IGroupParticipants, GroupParticipants>();

            // The rule each group holds for each of its members -- all of it is for them.
            // The API provisions one as somebody joins and a seeded membership joins nobody,
            // so without this the demo data is the one place the expense dialog cannot say
            // "this one was Ana's".
            builder.Services.AddScoped<IMemberSplitRules, MemberSplitRules>();
            builder.Services.AddScoped<IBillSplitRule, BillSplitRule>();
            builder.AddSeeder<MemberSplitRuleSeeder>();
            builder.AddSeeder<BillSplitRuleSeeder>();

            // And the "Even" rule, which the API gives a group as it is created and makes
            // its default split: what an expense filed under no category divides by.
            builder.Services.AddScoped<IEvenSplitRule, EvenSplitRule>();
            builder.AddSeeder<EvenSplitRuleSeeder>();

            builder.AddSeeder<CategorySeeder>();
            builder.AddSeeder<TransactionSeeder>();
            builder.AddSeeder<ReceiptInboxSeeder>();

            // The photos behind some of those expenses and receipts, uploaded to the same
            // bucket the API reads them from. Skipped when no storage is configured.
            builder.AddSeeder<ReceiptPhotoSeeder>();

            // Repayments, after the expenses. Without them every seeded balance only ever
            // grows: the Settle page has no history and a ledger filtered to settlements
            // is empty.
            builder.AddSeeder<SettlementSeeder>();

            // Demo bank data. Its provider has no connector, so nothing ever tries to
            // sync it; it exists so the inbox is not empty for anybody without Plaid.
            builder.AddSeeder<BankConnectionSeeder>();

            // People asked into a group who have not answered. Without them the Invited
            // card, the home page's "Waiting on you" and `invitations list` are all empty,
            // which made the two ways in to a group the least looked-at part of the app.
            builder.AddSeeder<GroupGuestSeeder>();

            // Identity provider. Reads the same users.json as UserSeeder but writes to
            // Keycloak rather than the database, so it depends on none of the above.
            builder.AddSeeder<KeycloakUserSeeder>();

            return builder;
        }
    }

    extension(IServiceCollection services)
    {
        private IServiceCollection AddSeedDataSources()
        {
            services.AddJsonSeedSource<GroupSeedDto>(opt => opt.Paths.Groups);
            services.AddJsonSeedSource<UserSeedDto>(opt => opt.Paths.Users);
            services.AddJsonSeedSource<CategorySeedDto>(opt => opt.Paths.Categories);
            services.AddJsonSeedSource<MerchantSeedDto>(opt => opt.Paths.Merchants);
            services.AddJsonSeedSource<TransactionSeedDto>(opt => opt.Paths.Transactions);
            services.AddJsonSeedSource<SettlementSeedDto>(opt => opt.Paths.Settlements);
            services.AddJsonSeedSource<BankConnectionSeedDto>(opt => opt.Paths.BankConnections);
            services.AddJsonSeedSource<GuestSeedDto>(opt => opt.Paths.Guests);
            services.AddJsonSeedSource<InboxReceiptSeedDto>(opt => opt.Paths.Receipts);
            return services;
        }

        private void AddJsonSeedSource<TDto>(Func<SeederOptions, string> pathSelector)
        {
            services.AddSingleton<ISeedDataSource<TDto>>(sp =>
            {
                var options = sp.GetRequiredService<IOptions<SeederOptions>>().Value;
                var logger = sp.GetRequiredService<ILogger<JsonArrayFileDataSource<TDto>>>();

                var path = pathSelector(options);

                return new JsonArrayFileDataSource<TDto>(path, logger);
            });
        }
    }
}
