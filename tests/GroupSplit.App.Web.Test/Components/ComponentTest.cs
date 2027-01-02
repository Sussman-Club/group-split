using Bunit;
using GroupSplit.App.Shared.Services;
using GroupSplit.App.Shared.Services.Commands;
using GroupSplit.App.Shared.Services.Users;
using GroupSplit.App.Shared.Services.Errors;
using GroupSplit.App.Shared.Services.Transactions;
using GroupSplit.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using MudBlazor;
using MudBlazor.Services;

namespace GroupSplit.App.Web.Test.Components;

/// <summary>
/// What every component test needs standing up before it can render anything: MudBlazor's
/// own services, a JS runtime that answers whatever it is asked, and the three things the
/// app's components inject almost universally -- the error presenter, the clock and the
/// notifier.
/// </summary>
/// <remarks>
/// The first of these were written against a defect nothing that ran could catch: the
/// group's summary cards keeping their all-time figures while the list under them showed
/// one month. The library they cover is now part of the coverage gate (#326).
/// </remarks>
public abstract class ComponentTest : BunitContext
{
    /// <summary>
    /// Renders as the live page unless the test said otherwise. Components skip their reads
    /// during a prerender (#593); a test about the prerender calls SetRendererInfo first.
    /// </summary>
    /// <remarks>
    /// Set on the first render rather than here: setting it starts the renderer, and after
    /// that no test could add the services it needs.
    /// </remarks>
    public override IRenderedComponent<TComponent> Render<TComponent>(Action<ComponentParameterCollectionBuilder<TComponent>>? parameterBuilder = null)
    {
        if (!_rendererInfoSet)
        {
            _rendererInfoSet = true;
            SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Server", isInteractive: true));
        }

        return base.Render(parameterBuilder);
    }

    private bool _rendererInfoSet;

    /// <summary>Renders the prerender's way, with no interactivity.</summary>
    protected void RenderAsPrerender()
    {
        _rendererInfoSet = true;
        SetRendererInfo(new Microsoft.AspNetCore.Components.RendererInfo("Static", isInteractive: false));
    }

    protected ComponentTest()
    {
        // Loose: these tests are about what a component asks the server for and what it
        // renders, and every JS call in the app is decoration -- the count-up animation,
        // the theme, the timezone probe. A strict runtime would only make each test
        // declare the decoration it does not care about.
        JSInterop.Mode = JSRuntimeMode.Loose;

        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddScoped<GroupSplit.App.Shared.Localization.ILanguagePersistence, GroupSplit.App.Shared.Localization.BrowserLanguagePersistence>();
        Services.AddScoped<GroupSplit.App.Shared.Localization.LanguagePreference>();

        Services.AddSingleton(Snackbar.Object);
        Services.AddSingleton<ApiErrorPresenter>();
        Services.AddSingleton(new DataChangeNotifier());
        Services.AddSingleton(Mock.Of<GroupSplit.App.Shared.Services.Banking.IInboxStateService>());
        var receiptInbox = new Mock<IReceiptsClient>();
        receiptInbox.Setup(client => client.ListReceiptInboxAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ReceiptInboxResponse>());
        Services.AddSingleton(receiptInbox.Object);
        Services.AddSingleton<InboxCountsTracker>();
        Services.AddSingleton<DashboardTracker>();
        Services.AddSingleton<InboxOverview>();
        // The inbox header opens the change stream; here it stays open and says nothing.
        Services.AddSingleton<ReceiptInboxChangesClient>(new SilentReceiptInboxChanges());
        Services.AddSingleton(provider => new ReceiptInboxLiveUpdates(provider.GetRequiredService<ReceiptInboxChangesClient>(),
            provider.GetRequiredService<DataChangeNotifier>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ReceiptInboxLiveUpdates>.Instance));
        Services.AddSingleton<ReceiptSuggestionCache>();
        Services.AddSingleton<LoadGuard>();

        // A plain mock rather than bUnit's runtime, and deliberately not an in-process one:
        // the clock then cannot ask the browser for an offset and keeps the machine's, which
        // is what it does under a server-rendered host before the layout has asked. A test
        // that needs to know what day this clock thinks it is has to read it from here --
        // it is not necessarily the UTC day.
        Services.AddSingleton(new LocalClock(Mock.Of<IJSRuntime>()));

        Services.AddSingleton(Mock.Of<IAuthService>());
        Services.AddSingleton(Mock.Of<IStaffClient>());
        Services.AddSingleton(Mock.Of<ISupportReportsClient>());
        Services.AddSingleton(new AppLinks());

        // Who is reading, which several screens ask so they can mark the reader's own row.
        // Answering "nobody" is a real state -- a page renders before the token is read --
        // and a test that cares about the highlight registers its own.
        Services.AddSingleton(Mock.Of<IUserLogin>());
        Services.AddSingleton(Mock.Of<IUsersClient>());

        // The expense dialog reads the bill behind an expense, and nearly none has one. A
        // mock answering "no bill" keeps that read from being something every test about
        // something else has to know exists -- the same reasoning as the division reader
        // below, and a test that is about a bill registers its own.
        Services.AddSingleton(Mock.Of<IReceiptCommands>());

        // Receipt files are optional too. Return an empty collection rather than the null
        // default from a loose mock, because components materialize the server response
        // directly into their state before rendering the rest of the dialog.
        ReceiptAttachments
            .Setup(client => client.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ReceiptAttachmentResponse>());
        Services.AddSingleton(ReceiptAttachments.Object);

        // And the rules a bill's lines divide by, for the same reason: the split control now
        // offers "By its bill", and choosing it renders a component that reads them. A test
        // about something else must not have to know that. One that cares registers its own
        // after this constructor, and the later registration is the one resolved.
        Services.AddSingleton(Mock.Of<ISplitRuleCommands>());

        // The production default. A test wanting a different answer registers its own after
        // this one, which is the point of the policy being a registration at all.
        Services.AddSingleton<IRemainderPolicy, LargestShareRemainderPolicy>();

        // Asked before every delete whether somebody on it has left the group. Nobody has,
        // unless a test about that says so by registering its own.
        Services.AddSingleton(Mock.Of<IDepartedDeleteGuard>());

        // Two dialogs say where an expense's shares came from, and the reader that answers
        // that joins a category to a rule to a version. Registered here, with clients that
        // answer "nothing", so a test about something else does not have to stand up three
        // services to render a dialog. A test that cares registers its own clients after
        // this constructor has run, and the later registration is the one resolved.
        Categories
            .Setup(client => client.GetCategoriesAsync(It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // A rule that has stood for one division since it was made, which is the smallest
        // thing the server can return: every rule has at least one version by construction,
        // and exactly one of them is open. A chain of none is a shape no run of the API
        // produces, and a test inheriting it would drive the reader into "that version
        // belongs to some other rule" through a response that cannot happen.
        SplitRules
            .Setup(client => client.GetSplitRuleVersionsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) =>
                new SplitRuleHistoryResponse(id, Guid.Empty, "A split",
                [
                    new SplitRuleVersionResponse(
                        Guid.NewGuid(), DateTimeOffset.UtcNow.AddYears(-1), null, new EvenSplitRuleDto())
                ]));

        Services.AddSingleton(Categories.Object);
        Services.AddSingleton(SplitRules.Object);

        Tags.Setup(client => client.GetTagsAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<GroupTagResponse>());
        Services.AddSingleton(Tags.Object);
    }

    /// <summary>The group's tags, which the expense dialogs and the settings read (#565). None by default.</summary>
    protected Mock<ITagsClient> Tags { get; } = new();

    /// <summary>
    /// The group's categories, which the expense dialogs read to fill their category picker.
    /// </summary>
    protected Mock<ICategoriesClient> Categories { get; } = new();

    protected Mock<ISplitRulesClient> SplitRules { get; } = new();

    protected Mock<IReceiptAttachmentCommands> ReceiptAttachments { get; } = new();

    /// <summary>Set up so a test can assert what a failure did or did not put in front of anybody.</summary>
    protected Mock<ISnackbar> Snackbar { get; } = new();

    protected DataChangeNotifier Changes => Services.GetRequiredService<DataChangeNotifier>();

    /// <summary>
    /// Puts the reader at a fixed offset from UTC, whatever the machine's zone, by giving the
    /// clock a browser that answers synchronously -- the WebAssembly case. Call it before the
    /// first render; the later registration is the one resolved.
    /// </summary>
    protected LocalClock ReaderAt(TimeSpan offset)
    {
        var js = new Mock<IJSInProcessRuntime>();

        js.Setup(runtime => runtime.Invoke<int>("gs.tzOffsetMinutes", It.IsAny<object?[]?>()))
            .Returns((int)offset.TotalMinutes);

        var clock = new LocalClock(js.Object);
        Services.AddSingleton(clock);

        return clock;
    }

    /// <summary>A change stream that connects and then never reports anything.</summary>
    private sealed class SilentReceiptInboxChanges() : ReceiptInboxChangesClient(new HttpClient())
    {
        public override async IAsyncEnumerable<string> Listen([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }
    }
}
