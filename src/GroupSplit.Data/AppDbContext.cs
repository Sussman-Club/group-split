using System.Runtime.ExceptionServices;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.Data;

public partial class AppDbContext : DbContext, IDataProtectionKeyContext
{
    /// <summary>
    /// Constructor for derived classes.
    /// </summary>
    /// <param name="options"></param>
    protected AppDbContext(DbContextOptions options) : base(options)
    {
    }

    public AppDbContext(DbContextOptions<AppDbContext> options) : this((DbContextOptions)options)
    {
    }

    /// <summary>
    /// The Data Protection key ring, which protects the bank access tokens.
    /// </summary>
    /// <remarks>
    /// The only <c>DbSet</c> property on the context; everything else is reached through
    /// <c>Set&lt;T&gt;()</c>. <see cref="IDataProtectionKeyContext"/> leaves no choice --
    /// the framework's key repository reads this member by name -- so it is here and
    /// nothing else is. The keys live in the app database so that every API instance
    /// unprotects what any other protected, and so that a database reset takes the keys
    /// with the ciphertext they open.
    /// </remarks>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SupportTicket>(entity =>
        {
            entity.Property(x => x.UpdatedAt).IsConcurrencyToken();
            entity.Property(x => x.Type).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Priority).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.ClassificationNeedsReview).HasDefaultValue(true);
            entity.HasIndex(x => x.ClassificationNeedsReview);
            entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(10000).IsRequired();
            entity.Property(x => x.ReproductionSteps).HasMaxLength(10000);
            entity.Property(x => x.AppVersion).HasMaxLength(64);
            entity.Property(x => x.Platform).HasMaxLength(64);
            entity.Property(x => x.OperatingSystemVersion).HasMaxLength(128);
            entity.Property(x => x.BrowserVersion).HasMaxLength(128);
            entity.Property(x => x.GitHubRepository).HasMaxLength(256);
            entity.HasOne<User>().WithMany().HasForeignKey(x => x.ReporterUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<User>().WithMany().HasForeignKey(x => x.AssignedUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<SupportTicket>().WithMany().HasForeignKey(x => x.DuplicateOfTicketId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.ReporterUserId, x.CreatedAt });
            entity.HasIndex(x => new { x.Status, x.Priority, x.CreatedAt });
            entity.HasIndex(x => new { x.AssignedUserId, x.Status });
            entity.HasIndex(x => new { x.GitHubRepository, x.GitHubIssueNumber });
        });
        modelBuilder.Entity<SupportTicketMessage>(entity =>
        {
            entity.Property(x => x.Visibility).HasConversion<string>().HasMaxLength(16);
            entity.Property(x => x.Body).HasMaxLength(10000).IsRequired();
            entity.HasOne<SupportTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany().HasForeignKey(x => x.AuthorUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => new { x.TicketId, x.CreatedAt });
        });
        modelBuilder.Entity<SupportTicketAttachment>(entity =>
        {
            entity.Property(x => x.ObjectKey).HasMaxLength(512).IsRequired();
            entity.Property(x => x.FileName).HasMaxLength(255).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.HasOne<SupportTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany().HasForeignKey(x => x.UploadedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => x.ObjectKey).IsUnique();
            entity.HasIndex(x => new { x.TicketId, x.UploadedAt });
        });
        modelBuilder.Entity<SupportTicketStatusChange>(entity =>
        {
            entity.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(32);
            entity.HasOne<SupportTicket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany().HasForeignKey(x => x.ChangedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => new { x.TicketId, x.ChangedAt });
        });

        modelBuilder.Entity<PushDevice>(entity =>
        {
            entity.Property(device => device.Token).HasMaxLength(4096).IsRequired();
            entity.HasIndex(device => device.Token).IsUnique();
            entity.HasIndex(device => device.UserId);
            entity.HasOne<User>().WithMany().HasForeignKey(device => device.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Notification>(entity =>
        {
            entity.Property(notification => notification.Text).HasMaxLength(Notification.TextLength).IsRequired();
            entity.HasIndex(notification => new { notification.UserId, notification.CreatedAt });
            // The daily sweep removes by age across every account.
            entity.HasIndex(notification => notification.CreatedAt);
            entity.HasOne<User>().WithMany().HasForeignKey(notification => notification.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<BackgroundJob>(entity =>
        {
            entity.Property(job => job.Type).HasMaxLength(128).IsRequired();
            entity.Property(job => job.Payload).IsRequired();
            entity.Property(job => job.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(job => job.Reason).HasMaxLength(256);
            entity.HasIndex(job => new { job.Status, job.AvailableAt });
            entity.HasIndex(job => new { job.Status, job.LeaseExpiresAt });
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.Property(user => user.FirstName).HasMaxLength(64);
            entity.Property(user => user.LastName).HasMaxLength(64);
            entity.Property(user => user.Email).HasMaxLength(128);
            entity.OwnsOne(user => user.Onboarding, onboarding =>
            {
                onboarding.Property(state => state.GroupId).HasColumnName("OnboardingGroupId");
                onboarding.Property(state => state.ChecklistDismissed).HasColumnName("OnboardingChecklistDismissed");
                onboarding.Property(state => state.ExpenseDismissed).HasColumnName("OnboardingExpenseDismissed");
                onboarding.Property(state => state.BankDismissed).HasColumnName("OnboardingBankDismissed");
            });

            entity.Navigation(user => user.Onboarding).IsRequired();

            // By name, like LeftReason: a row read in psql should say what it is.
            entity.Property(user => user.Kind)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();

            // The join carries a payload now -- who has archived which group -- so it is a
            // type rather than one EF keeps to itself. Pinned to the table and column names
            // EF had already chosen, so this is an added column and not a moved membership.
            entity.HasMany(user => user.Groups)
                .WithMany(group => group.Users)
                .UsingEntity<GroupMembership>(
                    right => right.HasOne<Group>().WithMany().HasForeignKey(membership => membership.GroupId),
                    left => left.HasOne<User>().WithMany().HasForeignKey(membership => membership.UserId),
                    join =>
                    {
                        join.ToTable("GroupUser");
                        join.Property(membership => membership.GroupId).HasColumnName("GroupsId");
                        join.Property(membership => membership.UserId).HasColumnName("UsersId");
                        join.HasKey(membership => new { membership.GroupId, membership.UserId });

                        // The database's, because EF inserts this row on its own behalf
                        // when a user is added to a group's members and never sees a
                        // constructor. Callers that know the moment overwrite it.
                        join.Property(membership => membership.JoinedAt)
                            .IsRequired()
                            .HasDefaultValueSql("CURRENT_TIMESTAMP")
                            .ValueGeneratedOnAdd();

                        // Stored by name, as a bank connection's status is, so a row read
                        // straight from the database says what happened.
                        join.Property(membership => membership.LeftReason)
                            .HasConversion<string>()
                            .HasMaxLength(16);

                        // Who ended it, kept only while that account exists.
                        join.HasOne<User>()
                            .WithMany()
                            .HasForeignKey(membership => membership.LeftByUserId)
                            .OnDelete(DeleteBehavior.SetNull);

                        // A departed membership is history, not a member. Every reach
                        // through Users or Groups -- Include, Any, Count, SelectMany,
                        // Collection().Query() -- goes through this row, so filtering it here
                        // is what keeps every "is this person a member" read meaning a
                        // current member without each one having to say so.
                        //
                        // Two things to know before reaching past it. IgnoreQueryFilters is
                        // query-wide: used inside a subquery of a read that is scoped through
                        // Users or Groups, it would let a departed person through that scope
                        // too. And loading a closed row into a context that tracks the group
                        // and the person puts them back into group.Users in memory, so a
                        // decision about a departed row has to be made from the row.
                        join.HasQueryFilter(membership => membership.LeftAt == null);
                    });

            entity.HasIndex(user => user.Email).IsUnique();
        });

        modelBuilder.Entity<GroupMembershipEvent>(entity =>
        {
            entity.Property(change => change.Kind)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();

            entity.Property(change => change.At).IsRequired();

            // A group's history goes with the group, and is all there is to read it by.
            entity.HasOne<Group>()
                .WithMany()
                .HasForeignKey(change => change.GroupId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // Restrict, like every reference to a person in history: accounts are anonymised
            // rather than deleted, and the stand-ins that are deleted are never members.
            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(change => change.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(change => change.ByUserId)
                .OnDelete(DeleteBehavior.SetNull);

            // Read as one group's story in order, or one person's across groups.
            entity.HasIndex(change => new { change.GroupId, change.At });
            entity.HasIndex(change => change.UserId);
        });

        modelBuilder.Entity<GroupGuest>(entity =>
        {
            entity.Property(guest => guest.Name).HasMaxLength(64).IsRequired();
            entity.Property(guest => guest.AddedAt).IsRequired();

            // Both concurrency tokens: every write that matters to a guest -- claiming,
            // removing, issuing or stopping a link -- changes one of them, so of two at the
            // same moment the second matches no row and fails instead of overwriting the
            // first. See GroupGuest.
            entity.Property(guest => guest.Token).HasMaxLength(64).IsConcurrencyToken();
            entity.Property(guest => guest.EndedAt).IsConcurrencyToken();

            entity.Property(guest => guest.EndReason)
                .HasConversion<string>()
                .HasMaxLength(16);

            entity.HasOne(guest => guest.Group)
                .WithMany(group => group.Guests)
                .HasForeignKey(guest => guest.GroupId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // Required, and restricted: this is who the group's money is recorded against,
            // so a guest without one could hold shares belonging to nobody -- and losing the
            // row would take them with it.
            entity.HasOne(guest => guest.Participant)
                .WithMany()
                .HasForeignKey(guest => guest.ParticipantUserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            // Courtesies on the row ("added by Daniel"), so those accounts going away must
            // not take the guest with them.
            entity.HasOne(guest => guest.AddedBy)
                .WithMany()
                .HasForeignKey(guest => guest.AddedByUserId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(guest => guest.LinkIssuedBy)
                .WithMany()
                .HasForeignKey(guest => guest.LinkIssuedByUserId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(guest => guest.EndedByUserId)
                .OnDelete(DeleteBehavior.SetNull);

            // The token is the whole lookup: somebody opens a URL and the only thing in it
            // is this. Unique because two rows answering to one token would be two
            // positions one link could claim. Many guests have none; Postgres does not count
            // nulls against a unique index.
            entity.HasIndex(guest => guest.Token).IsUnique();

            // Read on every membership question a group asks -- who may be given a share,
            // whose balance to show, whether this person has joined.
            entity.HasIndex(guest => new { guest.GroupId, guest.ParticipantUserId }).IsUnique();

            // A stand-in is made for one guest and nothing else, ever: a second row naming
            // it would be two guests holding one person's money. Unique on its own, so it
            // holds across groups and across ended rows too.
            entity.HasIndex(guest => guest.ParticipantUserId).IsUnique();

            // A removed or claimed guest is history, not a guest -- the same choice
            // GroupMembership makes with LeftAt, and for the same reason: every "is this
            // person a guest" read means a current one without each having to say so.
            // A removed guest then reads as departed everywhere a departed member does.
            entity.HasQueryFilter(guest => guest.EndedAt == null);
        });

        modelBuilder.Entity<InvitationOpened>(entity =>
        {
            entity.HasKey(opened => new { opened.GuestId, opened.UserId });

            entity.Property(opened => opened.OpenedAt).IsRequired();

            // Cascade from both parents, the way a bank match dismissal does: the row is a
            // fact about a pair and has nothing left to say once either half is gone. A
            // link ending does not delete the guest, so these are removed explicitly
            // whenever one does (GuestLinkExtensions.EndLink).
            //
            // EF warns that the guest's query filter would hide the principal of a required
            // relationship. Nothing reads these through a navigation: the one read joins
            // them to the live guests explicitly, which is the filter applied on purpose.
            entity.HasOne<GroupGuest>()
                .WithMany()
                .HasForeignKey(opened => opened.GuestId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(opened => opened.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // The one read there is: which links this account has open.
            entity.HasIndex(opened => opened.UserId);
        });

        modelBuilder.Entity<GroupJoinLink>(entity =>
        {
            entity.Property(link => link.Token).HasMaxLength(64).IsRequired();
            entity.Property(link => link.CreatedAt).IsRequired();
            entity.Property(link => link.ExpiresAt).IsRequired();

            entity.HasOne(link => link.Group)
                .WithMany(group => group.JoinLinks)
                .HasForeignKey(link => link.GroupId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(link => link.CreatedBy)
                .WithMany()
                .HasForeignKey(link => link.CreatedByUserId)
                .OnDelete(DeleteBehavior.SetNull);

            // The token is the whole lookup: somebody opens a URL and the only thing in it
            // is this. Unique because two rows answering to one token would be two groups
            // one link could let somebody into.
            entity.HasIndex(link => link.Token).IsUnique();

            // A group's own list, newest first, which is how the current link is found.
            entity.HasIndex(link => new { link.GroupId, link.CreatedAt });
        });

        modelBuilder.Entity<SettlementRequest>(entity =>
        {
            entity.Property(request => request.Token).HasMaxLength(64).IsRequired();
            entity.Property(request => request.Currency).HasMaxLength(Currencies.CodeLength).IsFixedLength().IsRequired();
            entity.Property(request => request.Amount).HasPrecision(18, 2).IsRequired();
            entity.Property(request => request.CreatedAt).IsRequired();
            entity.Property(request => request.CancelledAt).IsConcurrencyToken();
            entity.Property(request => request.ResolvedAt).IsConcurrencyToken();
            entity.Property(request => request.StaleAt).IsConcurrencyToken();
            entity.HasIndex(request => request.Token).IsUnique();
            entity.HasIndex(request => new { request.RecipientUserId, request.CreatedAt });
            entity.HasIndex(request => new { request.RequesterUserId, request.CreatedAt });
            entity.HasOne(request => request.Requester).WithMany().HasForeignKey(request => request.RequesterUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(request => request.Recipient).WithMany().HasForeignKey(request => request.RecipientUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SettlementRequestGroup>(entity =>
        {
            entity.HasKey(part => new { part.SettlementRequestId, part.GroupId });
            entity.Property(part => part.DebtAtCreation).HasPrecision(18, 2).IsRequired();
            entity.Property(part => part.RequestedAmount).HasPrecision(18, 2).IsRequired();
            entity.HasOne(part => part.SettlementRequest).WithMany(request => request.Groups)
                .HasForeignKey(part => part.SettlementRequestId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(part => part.Group).WithMany().HasForeignKey(part => part.GroupId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RecurringExpense>(entity =>
        {
            entity.Property(recurring => recurring.Template).IsRequired();
            entity.Property(recurring => recurring.Frequency).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(recurring => recurring.NextOn).IsConcurrencyToken();
            entity.Property(recurring => recurring.Problem).HasMaxLength(512);
            entity.HasOne(recurring => recurring.Group).WithMany().HasForeignKey(recurring => recurring.GroupId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(recurring => recurring.EnteredBy).WithMany().HasForeignKey(recurring => recurring.EnteredById)
                .OnDelete(DeleteBehavior.Restrict);
            // The job's question: which are due, among those still running.
            entity.HasIndex(recurring => new { recurring.StoppedAt, recurring.PausedAt, recurring.NextOn });
            entity.Property(recurring => recurring.AmountVaries).IsRequired().HasDefaultValue(false);
            entity.Property(recurring => recurring.PausedForNoCharge).IsRequired().HasDefaultValue(false);
            entity.Property(recurring => recurring.NameDrifts).IsRequired().HasDefaultValue(false);
            entity.Property(recurring => recurring.PreviousAmount).HasPrecision(18, 2);
        });

        modelBuilder.Entity<Group>(entity =>
        {
            entity.Property(group => group.Name).HasMaxLength(64).IsRequired();

            entity.Property(group => group.Currency)
                .HasMaxLength(Currencies.CodeLength)
                .IsFixedLength()
                .IsRequired()
                .HasDefaultValue(Currencies.Default);

            // By name, like the other enums, so a row read in psql says what it is.
            entity.Property(group => group.DefaultPeriod)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();

            // No action rather than restrict. Both refuse to delete a rule a group defaults to;
            // the difference is when they look. Restrict looks at once, so deleting a group --
            // whose rules cascade from it -- tripped over the group's own default before the
            // group row itself was gone, and no group could be deleted at all. No action looks
            // at the end of the statement, by which time the row pointing at the rule has
            // gone with it.
            entity.HasOne(group => group.DefaultSplitRule)
                .WithMany()
                .HasForeignKey(group => group.DefaultSplitRuleId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<SplitRule>(entity =>
        {
            entity.Property(rule => rule.Name).HasMaxLength(64).IsRequired();

            entity.HasOne(rule => rule.Group)
                .WithMany(group => group.SplitRules)
                .HasForeignKey(rule => rule.GroupId)
                .IsRequired();

            // A group's rules are picked from a list by name, so two with the same name
            // are two the member cannot tell apart -- "Dani" and "dani" included. The unique
            // index is on (GroupId, lower(Name)), which EF cannot express, so it lives in the
            // CaseInsensitiveNames migration under the name IX_SplitRule_GroupId_Name that the
            // services catch.
        });

        modelBuilder.Entity<SplitRuleVersion>(entity =>
        {
            entity.HasOne(version => version.SplitRule)
                .WithMany(rule => rule.Versions)
                .HasForeignKey(version => version.SplitRuleId)
                .IsRequired()
                // A rule's versions go when the rule does. Nothing is lost by that, because
                // a rule with a transaction pointing at any of its versions cannot be
                // deleted at all -- Transaction below restricts it, and the service says so
                // in words first.
                .OnDelete(DeleteBehavior.Cascade);

            // "What does this rule say now" is the commonest read there is -- every
            // category listing and every expense created under one -- and it is the
            // version whose SupersededAt is null. That there is only ever one of those is
            // a partial unique index, which is provider-specific and therefore lives in
            // PostgreSqlAppDbContext.
            entity.HasIndex(version => new { version.SplitRuleId, version.SupersededAt });
        });

        // TPT: a table per kind, which is what the kinds are. The base holds what every
        // version has -- which rule it belongs to, and the window it was the answer in --
        // and each kind holds what only it has, which for three of them is nothing at all.
        //
        // Unlike Transaction, which is TPH and says why. The difference is not taste: a
        // transaction is one shape with two readings, and the leaf columns it does have are
        // few and nullable by nature. A rule version is five shapes that share a window, and
        // TPH gave the one column any of them needs -- who the whole amount is for -- to all
        // five, nullable, with nothing but a discriminator and a check constraint standing
        // between a payer rule and a person it has no use for. Here it is a column in a table
        // that only exists for the kind that has it, required, and a row of the wrong kind
        // cannot hold it because there is nowhere to put it.
        //
        // What it buys beyond that is the participants. They hang off WeightedSplitRuleVersion
        // -- the middle layer, the only one that has weights -- so "a weight belongs to a
        // rule that divides in proportion" is a foreign key rather than care. Under one table
        // it pointed at the base, and nothing stopped a weight hanging off a rule with no
        // weights.
        //
        // The cost is joins, and there are five of them: a read that does not know which kind
        // it is about left-joins every leaf table and reads the kind off whichever one
        // matched, because that is where the discriminator went. Measured, not assumed --
        // EF prints it, and the shape is
        //
        //   FROM "SplitRuleVersion" LEFT JOIN each of the five ... INNER JOIN "SplitRule"
        //
        // which is what the old RuleVersion's four-table chain looked like too. The
        // difference is what the joins are on: every one of these is the primary key, one
        // row at most, on tables with a row per version and nothing else in them. It is the
        // price of the columns being where they belong, and it is paid on every division
        // read -- which is every expense written, edited or previewed. Worth knowing before
        // adding a sixth kind.
        modelBuilder.Entity<SplitRuleVersion>().UseTptMappingStrategy();

        modelBuilder.Entity<WeightedSplitRuleVersion>();
        modelBuilder.Entity<EvenSplitRuleVersion>();
        modelBuilder.Entity<PercentSplitRuleVersion>();
        modelBuilder.Entity<SharesSplitRuleVersion>();

        // Not optional, and quiet about it if forgotten: EF discovers a derived type only
        // where the model names it, so an unregistered kind is not a mapping error -- it is
        // stored as its base, read back as its base, and dispatched to the wrong handler.
        // Which looks like a rule that divides evenly for no reason anybody can see. It
        // carries nothing of its own, so its table is the key and nothing else: what an
        // itemized rule divides by is on each expense's bill.
        modelBuilder.Entity<ItemizedSplitRuleVersion>();

        modelBuilder.Entity<SoleSplitRuleVersion>(entity =>
        {
            // Required, and required in the table too, the table being this kind's alone: a
            // rule that puts the whole amount on somebody cannot be written without the
            // somebody.
            //
            // Restrict, like every other reference to a person: an account is anonymised
            // rather than erased, so nothing here should ever block -- except a stand-in for
            // an invitee, which really is deleted when the invitation is claimed or closed,
            // and which ISplitRuleRevisions moves these off first.
            entity.HasOne(version => version.User)
                .WithMany()
                .HasForeignKey(version => version.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SplitRuleParticipant>(entity =>
        {
            entity.Property(participant => participant.Weight).IsRequired();

            entity.HasOne(participant => participant.SplitRuleVersion)
                .WithMany(version => version.Participants)
                .HasForeignKey(participant => participant.SplitRuleVersionId)
                .IsRequired();

            entity.HasOne(participant => participant.User)
                .WithMany()
                .HasForeignKey(participant => participant.UserId)
                .IsRequired()
                // Rule versions are immutable history. A stand-in is removed only after
                // every current reference has moved, but old versions must keep their
                // principal row so they continue to say who held the weight then.
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(participant => new { participant.SplitRuleVersionId, participant.UserId }).IsUnique();
        });

        modelBuilder.Entity<Category>(entity =>
        {
            entity.Property(category => category.Name).HasMaxLength(64).IsRequired();

            entity.HasOne(category => category.Group)
                .WithMany(group => group.Categories)
                .HasForeignKey(category => category.GroupId)
                .IsRequired();

            // Refused rather than cascade or set-null: a rule several categories default
            // to is exactly the rule somebody will try to delete, and silently emptying
            // their defaults would change how every future expense in them is split
            // without saying so. No action rather than restrict, for the reason Group gives:
            // it still refuses that, and lets a group go with its categories and rules.
            entity.HasOne(category => category.DefaultSplitRule)
                .WithMany()
                .HasForeignKey(category => category.DefaultSplitRuleId)
                .OnDelete(DeleteBehavior.NoAction);

            // Inherited from the constraint Rule carried on (GroupId, Category), which is
            // the same statement now that the label has a table of its own, and since made
            // case-insensitive: "Food" and "food" are one category. The unique index is on
            // (GroupId, lower(Name)), which EF cannot express, so it lives in the
            // CaseInsensitiveNames migration under the name IX_Category_GroupId_Name that
            // CategoryService catches.
        });

        modelBuilder.Entity<TransactionSplit>(entity =>
        {
            entity.Property(split => split.Amount).IsRequired().HasPrecision(18, 2);

            entity.HasOne(split => split.Transaction)
                .WithMany(transaction => transaction.Splits)
                .HasForeignKey(split => split.TransactionId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // Restrict, not the cascade a required key gets by default. Deleting a person must
            // never delete what they owed: the group's balances add up only while every share
            // is still there. Stand-ins are the only users ever deleted, and only after their
            // shares have moved -- if one has not, the delete should fail, not succeed quietly.
            entity.HasOne(split => split.User)
                .WithMany()
                .HasForeignKey(split => split.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            // One row per person per transaction: a second would be a second opinion about
            // what they owed.
            entity.HasIndex(split => new { split.TransactionId, split.UserId }).IsUnique();

            // The balance query's access path -- every split this person is named in.
            entity.HasIndex(split => split.UserId);
        });

        modelBuilder.Entity<Transaction>(entity =>
        {
            entity.Property(transaction => transaction.Amount).IsRequired().HasPrecision(18, 2);

            entity.Property(transaction => transaction.DateTime).IsRequired();
            entity.Property(transaction => transaction.Name).HasMaxLength(128).IsRequired();
            entity.Property(transaction => transaction.Description).HasMaxLength(256);

            entity.Property(transaction => transaction.Currency)
                .HasMaxLength(Currencies.CodeLength)
                .IsFixedLength()
                .IsRequired()
                .HasDefaultValue(Currencies.Default);

            // Restrict, as on TransactionSplit: deleting whoever paid must not delete the
            // expense, and with it every share the group recorded on it.
            entity.HasOne(transaction => transaction.User)
                .WithMany(user => user.Transactions)
                .HasForeignKey(transaction => transaction.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            // Restrict, like the payer. Deleting an account anonymises the row rather than
            // removing it, so this never fires in practice; if something starts deleting
            // users, failing loudly beats losing who recorded the group's history.
            entity.HasOne(transaction => transaction.EnteredBy)
                .WithMany()
                .HasForeignKey(transaction => transaction.EnteredById)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            entity.Property(transaction => transaction.Source)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();

            // Restrict, like the payer: a group's expenses are its history, and nothing
            // deletes a group -- a personal one least of all.
            entity.HasOne(transaction => transaction.Group)
                .WithMany()
                .HasForeignKey(transaction => transaction.GroupId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            // Filing copies, then links. Unlinking a bank deletes its rows, and the
            // expenses they became lose the link and nothing else -- they are history,
            // not an import.
            // One to one: a bank row files into at most one expense, and an expense came
            // from at most one row. The unique index EF builds for it lets the nulls
            // through, which is every typed transaction.
            entity.HasOne(transaction => transaction.BankTransaction)
                .WithOne(row => row.FiledAs)
                .HasForeignKey<Transaction>(transaction => transaction.BankTransactionId)
                .OnDelete(DeleteBehavior.SetNull);

            // Restrict, not cascade: a merchant row is shared by every expense filed
            // against it, so deleting one must not take somebody's history. Nothing deletes
            // merchants today, and failing loudly is the right answer if something starts.
            entity.HasOne(transaction => transaction.Merchant)
                .WithMany(merchant => merchant.Transactions)
                .HasForeignKey(transaction => transaction.MerchantId)
                .OnDelete(DeleteBehavior.Restrict);

            // Restrict, not cascade or set-null: the version a transaction was divided by
            // is the only record of which division produced its splits, so deleting it
            // would quietly turn a recalculable expense into an unexplained set of amounts.
            // A rule nothing has been recorded under still deletes, versions and all.
            entity.HasOne(transaction => transaction.SplitRuleVersion)
                .WithMany(version => version.Transactions)
                .HasForeignKey(transaction => transaction.SplitRuleVersionId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(transaction => transaction.DateTime);

            // What each member paid in a group, and the group's expense ids the owed side
            // joins splits to. The PostgreSQL context makes it covering (#336).
            entity.HasIndex(transaction => new { transaction.GroupId, transaction.UserId });

            // A person's own expenses in a date range: the /transactions listing and the
            // duplicate check. It also backs the payer's foreign key.
            entity.HasIndex(transaction => new { transaction.UserId, transaction.DateTime });

            // Every expense listing filters on the group and orders by the date, and EF
            // adds the discriminator to that predicate itself, so the three travel
            // together often enough to be worth one index.
            entity.HasIndex(transaction => new { transaction.GroupId, transaction.DateTime });

        });

        modelBuilder.Entity<Expense>(entity =>
        {
            // On the leaf, so the column is nullable in the table -- a transfer is not
            // filed under anything and never was.
            //
            // Restrict, not cascade: deleting a category must not take the group's spending
            // history with it. Clearing the expenses' category first is the caller's job,
            // and failing loudly is the right answer if they did not.
            entity.HasOne(expense => expense.Category)
                .WithMany()
                .HasForeignKey(expense => expense.CategoryId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(expense => expense.CategoryId);

            // Set null, not cascade: the expenses a repeating expense created are the group's
            // history whatever happens to the schedule.
            entity.HasOne(expense => expense.RecurringExpense)
                .WithMany()
                .HasForeignKey(expense => expense.RecurringExpenseId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(expense => expense.RecurringExpenseId);

            // By name, like the source. Existing rows read None, which is what they are.
            entity.Property(expense => expense.BankCheck)
                .HasConversion<string>()
                .HasMaxLength(16)
                .HasDefaultValue(OccurrenceBankCheck.None);
        });

        modelBuilder.Entity<Transfer>();

        modelBuilder.Entity<ContributionAdjustment>(entity =>
        {
            // Cascade: the rows are the agreement's arithmetic, not anybody's record. Deleting
            // the agreement takes its effect on the balances with it.
            entity.HasOne(adjustment => adjustment.Agreement)
                .WithMany()
                .HasForeignKey(adjustment => adjustment.AgreementId)
                .OnDelete(DeleteBehavior.Cascade);

            // One row per person per month, whoever writes it.
            entity.HasIndex(adjustment => new { adjustment.AgreementId, adjustment.Month, adjustment.UserId }).IsUnique();
        });

        modelBuilder.Entity<ContributionAgreement>(entity =>
        {
            entity.Property(agreement => agreement.Amount).HasPrecision(18, 2);
            entity.Property(agreement => agreement.Currency)
                .HasMaxLength(Currencies.CodeLength)
                .IsFixedLength()
                .IsRequired();

            entity.HasOne(agreement => agreement.Group)
                .WithMany()
                .HasForeignKey(agreement => agreement.GroupId)
                .OnDelete(DeleteBehavior.Cascade);

            // Restrict, like a transaction's payer: an account is anonymised, not deleted.
            entity.HasOne(agreement => agreement.Contributor)
                .WithMany()
                .HasForeignKey(agreement => agreement.ContributorId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(agreement => agreement.CreatedBy)
                .WithMany()
                .HasForeignKey(agreement => agreement.CreatedById)
                .OnDelete(DeleteBehavior.Restrict);

            // Restrict on the category: deleting one an agreement counts must be a decision,
            // not something that quietly changes what the agreement covered.
            entity.HasMany(agreement => agreement.Categories)
                .WithMany()
                .UsingEntity(
                    "ContributionAgreementCategory",
                    right => right.HasOne(typeof(Category)).WithMany().HasForeignKey("CategoryId").OnDelete(DeleteBehavior.Restrict),
                    left => left.HasOne(typeof(ContributionAgreement)).WithMany().HasForeignKey("AgreementId").OnDelete(DeleteBehavior.Cascade));

            entity.HasMany(agreement => agreement.Participants)
                .WithMany()
                .UsingEntity(
                    "ContributionAgreementParticipant",
                    right => right.HasOne(typeof(User)).WithMany().HasForeignKey("UserId").OnDelete(DeleteBehavior.Restrict),
                    left => left.HasOne(typeof(ContributionAgreement)).WithMany().HasForeignKey("AgreementId").OnDelete(DeleteBehavior.Cascade));

            entity.HasIndex(agreement => agreement.GroupId);
        });

        // EF does not index the discriminator on its own, and Set<Expense>() filters on
        // nothing else.
        //
        // After the leaves, not inside the base's configuration: until EF has been told
        // they exist there is no hierarchy, so there is no discriminator to index and
        // naming one asks for a shadow property with no type. This used to work from
        // inside the block only by accident -- RuleVersion.Transactions was an
        // ICollection<Expense>, so configuring it first taught EF the hierarchy on the way
        // past. Deleting RuleVersion took that accident with it.
        modelBuilder.Entity<Transaction>().HasIndex("Discriminator");

        // The import side of the seam. Nothing below joins the ledger except
        // Transaction.BankTransactionId above, and that points this way, not back.
        modelBuilder.Entity<BankConnection>(entity =>
        {
            entity.Property(connection => connection.Provider).HasMaxLength(32).IsRequired();
            entity.Property(connection => connection.ProviderItemId).HasMaxLength(128).IsRequired();
            entity.Property(connection => connection.InstitutionName).HasMaxLength(128).IsRequired();
            entity.Property(connection => connection.AccessTokenCiphertext).IsRequired();
            entity.Property(connection => connection.LinkedAt).IsRequired();

            // Non-nullable with a false default: every connection that already exists was
            // never re-keyed, which is exactly what false says.
            entity.Property(connection => connection.AccountsRekeyed).IsRequired().HasDefaultValue(false);

            // By name, not number: the first enum in the schema, and the precedent.
            entity.Property(connection => connection.Status)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();

            // An item belongs to a person. Deleting the account takes the bank data with
            // it; there is nobody else it could belong to.
            entity.HasOne(connection => connection.User)
                .WithMany()
                .HasForeignKey(connection => connection.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // A bank linked twice is one connection; the exchange finds this row and
            // answers with it rather than making a second.
            entity.HasIndex(connection => new { connection.Provider, connection.ProviderItemId }).IsUnique();

            // Every listing's filter.
            entity.HasIndex(connection => connection.UserId);
        });

        modelBuilder.Entity<PendingBankLink>(entity =>
        {
            entity.Property(link => link.Provider).HasMaxLength(32).IsRequired();
            entity.Property(link => link.StartedAt).IsRequired();
            entity.Property(link => link.Attempts).IsRequired();

            // Both nullable and both protected: a row carries the public token until the
            // exchange happens and the item afterwards, and never usefully both.
            entity.Property(link => link.PublicTokenCiphertext);
            entity.Property(link => link.ItemCiphertext);

            // Same rule as a connection: a link belongs to the person who started it, and
            // deleting the account takes it with them.
            entity.HasOne(link => link.User)
                .WithMany()
                .HasForeignKey(link => link.UserId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // What the sweep reads: the oldest links still worth another attempt.
            entity.HasIndex(link => new { link.Attempts, link.StartedAt });
        });

        modelBuilder.Entity<LinkedAccount>(entity =>
        {
            entity.Property(account => account.ProviderAccountId).HasMaxLength(128).IsRequired();
            entity.Property(account => account.Name).HasMaxLength(128).IsRequired();
            entity.Property(account => account.Mask).HasMaxLength(8);
            entity.Property(account => account.Type).HasMaxLength(32).IsRequired();
            entity.Property(account => account.Subtype).HasMaxLength(32);

            entity.Property(account => account.Currency)
                .HasMaxLength(Currencies.CodeLength)
                .IsFixedLength()
                .IsRequired()
                .HasDefaultValue(Currencies.Default);

            entity.HasOne(account => account.Connection)
                .WithMany(connection => connection.Accounts)
                .HasForeignKey(account => account.BankConnectionId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(account => new { account.BankConnectionId, account.ProviderAccountId }).IsUnique();
        });

        modelBuilder.Entity<BankTransaction>(entity =>
        {
            entity.Property(row => row.ProviderTransactionId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Date).IsRequired();
            entity.Property(row => row.Amount).IsRequired().HasPrecision(18, 2);
            entity.Property(row => row.Description).HasMaxLength(256).IsRequired();
            entity.Property(row => row.MerchantName).HasMaxLength(128);
            entity.Property(row => row.ProviderCategory).HasMaxLength(64);
            entity.Property(row => row.ProviderCategoryDetailed).HasMaxLength(96);
            entity.Property(row => row.PaymentChannel).HasMaxLength(32);
            entity.Property(row => row.City).HasMaxLength(64);
            entity.Property(row => row.CategoryIconUrl).HasMaxLength(512);
            entity.Property(row => row.Pending).IsRequired();
            entity.Property(row => row.RawJson).IsRequired();
            entity.Property(row => row.ImportedAt).IsRequired();

            entity.Property(row => row.Currency)
                .HasMaxLength(Currencies.CodeLength)
                .IsFixedLength()
                .IsRequired()
                .HasDefaultValue(Currencies.Default);

            entity.Property(row => row.Status)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();

            entity.HasOne(row => row.Account)
                .WithMany(account => account.Transactions)
                .HasForeignKey(row => row.LinkedAccountId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // The posted row remembers the pending one it replaced. Both are kept, so this
            // is a courtesy pointer and losing the old row must not take the new one.
            entity.HasOne(row => row.Replaces)
                .WithMany()
                .HasForeignKey(row => row.ReplacesId)
                .OnDelete(DeleteBehavior.SetNull);

            // Restrict for the same reason the ledger's side is: the row is shared.
            entity.HasOne(row => row.Merchant)
                .WithMany()
                .HasForeignKey(row => row.MerchantId)
                .OnDelete(DeleteBehavior.Restrict);

            // The dedup key every upsert relies on: the provider's id, within the account.
            entity.HasIndex(row => new { row.LinkedAccountId, row.ProviderTransactionId }).IsUnique();

            // The inbox: this person's accounts, and this status.
            //
            // The date on the end no longer serves the listing. Both the span it narrows by
            // and the order it is read in are the authorized date falling back to the
            // posting one, which is a COALESCE no index on either column alone can answer --
            // so a page of a span is filtered and sorted, over a few hundred rows an
            // account, rather than read in stored order. Cheaper than the stored column that
            // would restore it, and the date still earns its place here for the replay
            // BankSyncService does over an account's posted rows.
            entity.HasIndex(row => new { row.LinkedAccountId, row.Status, row.Date });
        });

        modelBuilder.Entity<ReceiptMatchDismissal>(entity =>
        {
            entity.HasOne(item => item.Receipt).WithMany().HasForeignKey(item => item.ReceiptId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Expense).WithMany().HasForeignKey(item => item.ExpenseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(item => new { item.ReceiptId, item.ExpenseId }).IsUnique();
        });

        modelBuilder.Entity<BankMatchDismissal>(entity =>
        {
            entity.Property(dismissal => dismissal.DismissedAt).IsRequired();

            // Cascade from both parents. The row is an opinion about a pair, so it has
            // nothing left to say once either half of the pair is gone -- and Postgres is
            // happy with two cascade paths into a leaf table.
            entity.HasOne(dismissal => dismissal.BankTransaction)
                .WithMany()
                .HasForeignKey(dismissal => dismissal.BankTransactionId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(dismissal => dismissal.Transaction)
                .WithMany()
                .HasForeignKey(dismissal => dismissal.TransactionId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);

            // Dismissing the same pair twice is the same answer, not a second one; and the
            // index is also how every suggestion query asks whether it has been answered.
            entity.HasIndex(dismissal => new { dismissal.BankTransactionId, dismissal.TransactionId }).IsUnique();
        });

        modelBuilder.Entity<Merchant>(entity =>
        {
            entity.Property(merchant => merchant.Name).HasMaxLength(128).IsRequired();
            entity.Property(merchant => merchant.NormalizedName).HasMaxLength(128).IsRequired();
            entity.Property(merchant => merchant.LogoUrl).HasMaxLength(512);
            entity.Property(merchant => merchant.FirstSeenAt).IsRequired();

            // One row per place. The resolver reads this index before every insert, so a
            // sync that meets Lidl on forty rows creates one merchant and links forty.
            entity.HasIndex(merchant => merchant.NormalizedName).IsUnique();
        });

        modelBuilder.Entity<Receipt>(entity =>
        {
            entity.Property(r => r.Subtotal).HasPrecision(18, 2);
            entity.Property(r => r.MerchantName).HasMaxLength(128);
            entity.HasOne(r => r.Merchant).WithMany().HasForeignKey(r => r.MerchantId).OnDelete(DeleteBehavior.SetNull);
            entity.Property(r => r.Tax).HasPrecision(18, 2);
            entity.Navigation(r => r.Charges).AutoInclude();
            entity.Property(r => r.Total).HasPrecision(18, 2);
            entity.HasOne(r => r.Expense).WithOne(e => e.Receipt)
                .HasForeignKey<Receipt>(r => r.ExpenseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<User>().WithMany().HasForeignKey(r => r.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(r => r.OwnerUserId);
            entity.Property(r => r.ObservedFingerprint).HasMaxLength(64);
            entity.HasIndex(r => new { r.OwnerUserId, r.ObservedFingerprint });
            entity.Property(r => r.ImportFingerprint).HasMaxLength(64);
            entity.HasIndex(r => new { r.OwnerUserId, r.ImportFingerprint }).IsUnique();
        });

        modelBuilder.Entity<ReceiptAttachment>(entity =>
        {
            entity.Property(attachment => attachment.ObjectKey).HasMaxLength(512).IsRequired();
            entity.Property(attachment => attachment.FileName).HasMaxLength(256).IsRequired();
            entity.Property(attachment => attachment.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(attachment => attachment.UploadedAt).IsRequired();
            entity.HasOne(attachment => attachment.Expense).WithMany(expense => expense.ReceiptAttachments)
                .HasForeignKey(attachment => attachment.ExpenseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(attachment => attachment.Receipt).WithMany(receipt => receipt.Attachments)
                .HasForeignKey(attachment => attachment.ReceiptId).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(attachment => attachment.ExpenseId);
            entity.HasIndex(attachment => attachment.ReceiptId);
            entity.HasIndex(attachment => attachment.ObjectKey).IsUnique();
        });

        modelBuilder.Entity<ReceiptCharge>(entity =>
        {
            entity.Property(c => c.Name).HasMaxLength(128);
            entity.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
            entity.Property(c => c.Basis).HasConversion<string>().HasMaxLength(16);
            entity.Property(c => c.Amount).HasPrecision(18, 2);
            entity.Property(c => c.Rate).HasPrecision(9, 4);
            entity.Property(c => c.TaxAmount).HasPrecision(18, 2);
            entity.Property(c => c.TaxRate).HasPrecision(9, 4);
            entity.HasOne(c => c.Receipt).WithMany(r => r.Charges)
                .HasForeignKey(c => c.ReceiptId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReceiptItem>(entity =>
        {
            entity.Property(i => i.Name).HasMaxLength(128).IsRequired();
            entity.Property(i => i.NormalizedName).HasMaxLength(128).IsRequired();
            entity.Property(i => i.Description).HasMaxLength(1000);
            entity.Property(i => i.UnitPrice).HasPrecision(18, 2);
            entity.Property(i => i.Quantity).HasPrecision(18, 3);
            entity.Property(i => i.TotalPrice).HasPrecision(18, 2);
            entity.Property(i => i.TaxAmount).HasPrecision(18, 2).HasDefaultValue(0m);
            entity.Property(i => i.TaxRate).HasPrecision(9, 4);
            entity.HasOne(i => i.Receipt).WithMany(r => r.Items)
                .HasForeignKey(i => i.ReceiptId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(i => i.SplitRuleVersion).WithMany()
                .HasForeignKey(i => i.SplitRuleVersionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UserIdentity>(entity =>
        {
            entity.Property(userIndentity => userIndentity.IdentityId)
                .IsRequired()
                .HasMaxLength(128);

            entity.HasIndex(userIdentity => userIdentity.IdentityId).IsUnique();

            entity.HasOne(userIdentity => userIdentity.User)
                .WithOne(user => user.Identity)
                .HasForeignKey<UserIdentity>("UserId")
                .IsRequired();
        });

        modelBuilder.Entity<PendingLoginDeletion>(entity =>
        {
            // The same subject the identity row holds. Unique because a login is deleted once;
            // a second row for it would only be a second sweep doing the same work.
            entity.Property(pending => pending.IdentityId)
                .IsRequired()
                .HasMaxLength(128);

            entity.HasIndex(pending => pending.IdentityId).IsUnique();

            entity.Property(pending => pending.RequestedAt).IsRequired();
            entity.Property(pending => pending.Attempts).IsRequired();
        });

        var modelEntities = modelBuilder.Model.GetEntityTypes().ToList();

        // Ensure all entities inheriting from base Entity have a primary key on Id
        foreach (var entityType in modelEntities
                     .Where(t => typeof(Entity).IsAssignableFrom(t.ClrType) && t.ClrType != typeof(Entity)))
        {
            if (!typeof(Entity).IsAssignableFrom(entityType.ClrType))
            {
                continue;
            }

            if (modelEntities.Any(parent => entityType.ClrType.IsAssignableTo(parent.ClrType)))
            {
                continue; // If there is a father the primary key is defined there.
            }

            var builder = modelBuilder.Entity(entityType.ClrType);
            builder.HasKey("Id");
        }

        ConfigureStaffOperations(modelBuilder);
        base.OnModelCreating(modelBuilder);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var names = RecordMerchantNames();
        var recorded = RecordMembershipEvents();
        var contributions = ContributionChanges();

        try
        {
            // Nothing in the app that touches an agreement's months saves synchronously;
            // blocking here keeps one code path for the arithmetic.
            return contributions.Any
                ? SaveWithContributions(contributions, acceptAllChangesOnSuccess, CancellationToken.None).GetAwaiter().GetResult()
                : base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch
        {
            Forget(recorded);
            foreach (var name in names)
            {
                Entry(name).State = EntityState.Detached;
            }

            throw;
        }
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        var names = await RecordMerchantNamesAsync(cancellationToken);
        var recorded = RecordMembershipEvents();
        var contributions = ContributionChanges();

        try
        {
            return contributions.Any
                ? await SaveWithContributions(contributions, acceptAllChangesOnSuccess, cancellationToken)
                : await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch
        {
            Forget(recorded);
            foreach (var name in names)
            {
                Entry(name).State = EntityState.Detached;
            }

            throw;
        }
    }

    /// <summary>What a save touches that a monthly contribution may depend on (#524).</summary>
    private sealed record ContributionTouch(HashSet<(Guid GroupId, DateOnly Month)> Months, HashSet<Guid> Transactions,
        HashSet<Guid> Agreements)
    {
        public bool Any => Months.Count > 0 || Transactions.Count > 0 || Agreements.Count > 0;
    }

    /// <summary>
    /// The months of every expense this save adds, changes or deletes -- before and after the
    /// change -- and the agreements it adds or changes, for <see cref="SaveWithContributions"/>.
    /// </summary>
    /// <remarks>
    /// A split edited on its own leaves its expense unchanged, so its expense is looked up
    /// in the database when it is not tracked here.
    /// </remarks>
    private ContributionTouch ContributionChanges()
    {
        ChangeTracker.DetectChanges();
        var touched = new ContributionTouch([], [], []);
        foreach (var entry in ChangeTracker.Entries<Expense>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            touched.Months.Add((entry.Entity.GroupId, ContributionAdjustments.MonthOf(entry.Entity.DateTime)));
            if (entry.State is not EntityState.Added)
            {
                touched.Months.Add((entry.OriginalValues.GetValue<Guid>(nameof(Expense.GroupId)),
                    ContributionAdjustments.MonthOf(entry.OriginalValues.GetValue<DateTimeOffset>(nameof(Expense.DateTime)))));
            }
        }

        var tracked = ChangeTracker.Entries<Transaction>().ToDictionary(entry => entry.Entity.Id, entry => entry.Entity);
        foreach (var entry in ChangeTracker.Entries<TransactionSplit>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            // Only an expense's splits count. A tracked one says its month itself; any other
            // is looked up in the database.
            if (!tracked.TryGetValue(entry.Entity.TransactionId, out var transaction))
            {
                touched.Transactions.Add(entry.Entity.TransactionId);
            }
            else if (transaction is Expense expense)
            {
                touched.Months.Add((expense.GroupId, ContributionAdjustments.MonthOf(expense.DateTime)));
            }
        }

        foreach (var entry in ChangeTracker.Entries<ContributionAgreement>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                touched.Agreements.Add(entry.Entity.Id);
            }
        }

        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.Metadata.Name is "ContributionAgreementCategory" or "ContributionAgreementParticipant" &&
                entry.State is EntityState.Added or EntityState.Deleted)
            {
                touched.Agreements.Add((Guid)entry.Property("AgreementId").CurrentValue!);
            }
        }

        return touched;
    }

    /// <summary>
    /// Saves, rewrites the contribution adjustments the save made stale, and saves those, all
    /// or nothing.
    /// </summary>
    /// <remarks>
    /// The rewrite comes after the save, so the arithmetic reads the expenses as they now are.
    /// The groups' agreements are locked first: two expenses saved in one month at the same
    /// moment would each compute it without the other.
    /// </remarks>
    private async Task<int> SaveWithContributions(ContributionTouch touched, bool acceptAllChangesOnSuccess,
        CancellationToken ct)
    {
        if (touched.Transactions.Count > 0)
        {
            var ids = touched.Transactions.ToList();
            var expenses = await Set<Expense>().AsNoTracking()
                .Where(expense => ids.Contains(expense.Id))
                .Select(expense => new { expense.GroupId, expense.DateTime })
                .ToListAsync(ct);
            foreach (var expense in expenses)
            {
                touched.Months.Add((expense.GroupId, ContributionAdjustments.MonthOf(expense.DateTime)));
            }
        }

        var groupIds = touched.Months.Select(month => month.GroupId).Distinct().ToArray();
        if (touched.Agreements.Count == 0 &&
            !await Set<ContributionAgreement>().AnyAsync(agreement => groupIds.Contains(agreement.GroupId), ct))
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
        }

        // The tests' in-memory provider has neither transactions nor locks.
        if (!Database.IsRelational())
        {
            return await SaveAndRecompute(touched, () => { }, ct);
        }

        // Inside a caller's transaction there is nothing to open: it commits both or neither.
        if (Database.CurrentTransaction is not null)
        {
            await LockAgreements(touched, groupIds, ct);
            return await SaveAndRecompute(touched, () => { }, ct);
        }

        // Retried like any save until the first half is done. After that the change tracker
        // counts it as saved, so a retry would write nothing and report success; the failure
        // goes to the caller instead.
        var saved = 0;
        var half = false;
        ExceptionDispatchInfo? failed = null;
        await Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            try
            {
                await using var transaction = await Database.BeginTransactionAsync(ct);
                await LockAgreements(touched, groupIds, ct);
                saved = await SaveAndRecompute(touched, () => half = true, ct);
                await transaction.CommitAsync(ct);
            }
            catch (Exception exception) when (half)
            {
                failed = ExceptionDispatchInfo.Capture(exception);
            }
        });
        failed?.Throw();
        return saved;
    }

    private Task LockAgreements(ContributionTouch touched, Guid[] groupIds, CancellationToken ct)
    {
        var agreementIds = touched.Agreements.ToArray();
        return Database.ExecuteSqlAsync(
            $"""
             SELECT 1 FROM "ContributionAgreement"
             WHERE "GroupId" = ANY({groupIds}) OR "Id" = ANY({agreementIds})
             ORDER BY "Id" FOR UPDATE
             """, ct);
    }

    private async Task<int> SaveAndRecompute(ContributionTouch touched, Action saved, CancellationToken ct)
    {
        var written = await base.SaveChangesAsync(true, ct);
        saved();
        await ContributionAdjustments.Recompute(this, touched.Months, ct);
        var agreementIds = touched.Agreements.ToList();
        foreach (var agreement in await ContributionAdjustments.Current(this)
                     .Include(agreement => agreement.Categories)
                     .Include(agreement => agreement.Participants)
                     .Where(agreement => agreementIds.Contains(agreement.Id))
                     .ToListAsync(ct))
        {
            await ContributionAdjustments.Recompute(this, agreement, ct);
        }

        return written + await base.SaveChangesAsync(true, ct);
    }

    /// <summary>
    /// Adds a <see cref="GroupMembershipEvent"/> for every membership this save creates,
    /// closes or reopens, and every guest it adds or ends, so the history is written in the
    /// same transaction as the change.
    /// </summary>
    /// <remarks>
    /// Here rather than beside each caller because a membership moves from several places --
    /// creating a group adds one through <c>Group.Users</c>, joining and claiming through the
    /// joiner, leaving and removal through the group service, the seeder through both -- and
    /// a history that depends on each of them remembering is one that will have gaps.
    /// <para>
    /// DetectChanges first: a membership added through the skip navigation is not an entry
    /// of its own until it has run, and SaveChanges would only run it after this has looked.
    /// </para>
    /// </remarks>
    private List<GroupMembershipEvent> RecordMembershipEvents()
    {
        ChangeTracker.DetectChanges();

        var recorded = new List<GroupMembershipEvent>();

        foreach (var entry in ChangeTracker.Entries<GroupMembership>().ToList())
        {
            var membership = entry.Entity;
            GroupMembershipEvent? change = null;

            if (entry.State is EntityState.Added)
            {
                change = new GroupMembershipEvent
                {
                    Kind = MembershipEventKind.Joined,
                    // Unset when the row came through Group.Users and the database default
                    // is to fill it in; now is that default, a moment early.
                    At = membership.JoinedAt == default ? DateTimeOffset.UtcNow : membership.JoinedAt,
                    ByUserId = membership.UserId
                };
            }
            else if (entry.State is EntityState.Modified)
            {
                var wasOpen = entry.Property(row => row.LeftAt).OriginalValue is null;
                var isOpen = membership.LeftAt is null;

                if (wasOpen && !isOpen)
                {
                    change = new GroupMembershipEvent
                    {
                        Kind = membership.LeftReason switch
                        {
                            LeftReason.Removed => MembershipEventKind.Removed,
                            LeftReason.AccountDeleted => MembershipEventKind.AccountDeleted,
                            _ => MembershipEventKind.Left
                        },
                        At = membership.LeftAt!.Value,
                        ByUserId = membership.LeftByUserId
                    };
                }
                else if (!wasOpen && isOpen)
                {
                    change = new GroupMembershipEvent
                    {
                        Kind = MembershipEventKind.Rejoined,
                        At = membership.JoinedAt,
                        ByUserId = membership.UserId
                    };
                }
            }

            if (change is null)
            {
                continue;
            }

            change.GroupId = membership.GroupId;
            change.UserId = membership.UserId;

            Add(change);
            recorded.Add(change);
        }

        // A guest's place is history too, and moves from as many places: adding them, the
        // group removing them, and whoever holds their link claiming them.
        foreach (var entry in ChangeTracker.Entries<GroupGuest>().ToList())
        {
            var guest = entry.Entity;
            GroupMembershipEvent? change = null;

            if (entry.State is EntityState.Added)
            {
                change = new GroupMembershipEvent
                {
                    Kind = MembershipEventKind.GuestAdded,
                    At = guest.AddedAt,
                    ByUserId = guest.AddedByUserId ?? guest.AddedBy?.Id
                };
            }
            else if (entry.State is EntityState.Modified &&
                     entry.Property(row => row.EndedAt).OriginalValue is null &&
                     guest.EndedAt is { } endedAt)
            {
                change = new GroupMembershipEvent
                {
                    Kind = guest.EndReason == GuestEndReason.Claimed
                        ? MembershipEventKind.GuestClaimed
                        : MembershipEventKind.GuestRemoved,
                    At = endedAt,
                    ByUserId = guest.EndedByUserId
                };
            }

            if (change is null)
            {
                continue;
            }

            change.GroupId = guest.GroupId == default ? guest.Group.Id : guest.GroupId;
            change.UserId = guest.ParticipantUserId == default ? guest.Participant.Id : guest.ParticipantUserId;

            Add(change);
            recorded.Add(change);
        }

        return recorded;
    }

    /// <summary>
    /// Takes back the events a failed save added. The membership change they describe is
    /// still pending, or has been abandoned -- the joiner detaches a row that lost a race --
    /// and either way the next save records it afresh if it happens at all. Left tracked,
    /// they would be written by that next save beside a second copy, or with nothing behind
    /// them.
    /// </summary>
    private void Forget(List<GroupMembershipEvent> recorded)
    {
        foreach (var change in recorded)
        {
            Entry(change).State = EntityState.Detached;
        }
    }
}
