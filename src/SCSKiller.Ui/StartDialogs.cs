using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using SCSKiller.Core;
using SCSKiller.Core.App;
using SCSKiller.Ui.Controls;
using SCSKiller.Ui.Models;

namespace SCSKiller.Ui;

/// <summary>The first-run welcome, or a later start's one-time questions and What's new for a new version, once the
/// window first shows.</summary>
static class StartDialogs
{
    public static void WhenShown(Window main)
    {
        var core = Host.Core;
        Func<Task> run;
        if (!core.Settings.WelcomeSeen)
        {
            WhatsNew.AtStart(Host.Store, firstRun: true, AppVersion.Current);
            var fetch = WelcomeContent.FetchAsync();   // at most 3 s, from now rather than from the first show
            run = async () =>
            {
                if (await StartFlow.WelcomeAsync(core, () => AskWelcomeAsync(fetch))) App.SignInWithPatreon();
                await StartFlow.TraversalAsync(core, AskTraversalAsync);
            };
        }
        else run = async () =>
        {
            await StartFlow.QuestionsAsync(core, AskActiveCheckAsync, AskDiagnosticsAsync);
            await StartFlow.TraversalAsync(core, AskTraversalAsync);
            // recorded before it shows: if another dialog is up, About shows it
            if (WhatsNew.AtStart(Host.Store, firstRun: false, AppVersion.Current) is { } news) await TryShowAsync(WhatsNewDialog.Build(news));
            await AskSupportAsync(main);
        };
        main.Opened += Once;

        async void Once(object? _, EventArgs __)
        {
            main.Opened -= Once;
            if (AppStore.Moved == null && core.Settings.SupportFirstUse == null) SaveSupport(core, core.Settings with { SupportFirstUse = DateTimeOffset.UtcNow });
            await run();
        }
    }

    static bool dialogShown;

    static async Task<ContentDialogResult?> TryShowAsync(ContentDialog dialog)
    {
        if (App.Main.TryShowDialog(dialog) is not { } shown)
        {
            await DialogLayer.Dropped(dialog);
            return null;
        }
        dialogShown = true;
        return await shown;
    }

    // a start question waits for a dialog opened before it: dropped, a first run's welcome would hold the recorders
    static async Task<ContentDialogResult?> AskAsync(ContentDialog dialog)
    {
        dialogShown = true;
        return await App.Main.Dialogs.ShowWhenFreeAsync(dialog);
    }

    /// <summary>Checked once per opening, last. A skipped opening costs no try, and a try is spent as it shows: quitting from it counts as X.</summary>
    static async Task AskSupportAsync(Window main)
    {
        try
        {
            if (Host.Core is not ScsKiller k || AppStore.Moved != null || !SupportPopup.TimeToAsk(k.Settings, DateTimeOffset.UtcNow)) return;
            // true until a scan has listed the games, which the rule reads too
            for (var i = 0; i < SupportPopup.ListChecks && await Task.Run(() => k.GameRunning()); i++) await Task.Delay(SupportPopup.ListCheckEvery);
            var earned = await Task.Run(() => SupportPopup.Earned(k.Games, k.Store.LoadGame));
            var gameOpen = await Task.Run(() => k.GameRunning());
            // nothing awaits from here to the show
            var compiling = Busy.IsHeld() || k.Compiling || k.Queue.Any(q => !q.PlanCheck && Fmt.Active(q));
            if (dialogShown || !main.IsVisible || main.WindowState == WindowState.Minimized
                || !SupportPopup.Due(k.Settings, DateTimeOffset.UtcNow, App.Account.SignedIn, gameOpen, compiling, earned)
                || App.Main.TryShowDialog(SupportDialog()) is not { } shown) return;
            SaveSupport(k, SupportPopup.Asked(k.Settings, DateTimeOffset.UtcNow));
            var answer = await shown;
            if (answer == ContentDialogResult.None) return;
            SaveSupport(k, SupportPopup.Answered(k.Settings));
            if (answer == ContentDialogResult.Primary) await main.Launcher.LaunchUriAsync(new Uri(SupportPopup.Link));
        }
        catch (Exception e) { Host.Log?.Report($"the support popup failed: {e.Message}"); }
    }

    // a settings.json that can't be written costs a repeat of the popup, never the app or the answer on screen
    static void SaveSupport(IScsKiller core, Settings s)
    {
        try { core.Settings = s; }
        catch (Exception e) { Host.Log?.Report($"the support popup's state wasn't saved: {e.Message}"); }
    }

    /// <summary>Primary: the Patreon page, Secondary: no, each never asked again. X or Esc: <see cref="ContentDialogResult.None"/>.</summary>
    public static ContentDialog SupportDialog() => new()
    {
        Title = "Enjoying SCSKiller?", Content = "If it's been useful to you, you can support it on Patreon.",
        PrimaryButtonText = "Okay, you earned it, take my money", SecondaryButtonText = "Stop bothering me, shader man",
        ShowsX = true, StackedButtons = true,
    };

    static async Task<WelcomeAnswer?> AskWelcomeAsync(Task<WelcomeContent?> fetch)
    {
        var (dialog, answer) = Welcome(await fetch ?? WelcomeContent.Default);
        Host.Log?.Report("first-run welcome: opening");
        var result = await AskAsync(dialog);
        Host.Log?.Report($"first-run welcome: closed ({result})");
        return result is { } r ? answer(r) : null;
    }

    /// <summary>The server's text or the bundled one, as plain text.</summary>
    public static (ContentDialog Dialog, Func<ContentDialogResult, WelcomeAnswer> Answer) Welcome(WelcomeContent c)
    {
        var panel = new StackPanel { Spacing = 12 };
        foreach (var p in c.Paragraphs) panel.Children.Add(new TextBlock { Text = p, TextWrapping = TextWrapping.Wrap });
        if (c.Link != null) panel.Children.Add(new HyperlinkButton { Content = c.Link.Text, NavigateUri = new Uri(c.Link.Url), Padding = new(0) });
        // an install from before the box has none: its setting stays
        var record = Host.Core is ScsKiller { AwaitsWelcome: false } ? null : new CheckBox { IsChecked = ScsKiller.RecorderTicked && Host.Core.Settings.RecordAllGames, Content = new TextBlock { Text = "Record in all compatible games", TextWrapping = TextWrapping.Wrap } };
        if (record != null)
        {
            AutomationProperties.SetName(record, "Record in all compatible games");
            panel.Children.Add(record);
        }
        var share = Box(c.Share);
        var diagnostics = Box("Share diagnostics to help fix problems");
        var active = Box("Send an anonymous daily check", "Helps us count active installs so we can size our servers. Once a day, the app's version and GPU vendor, no identifier.");
        panel.Children.AddRange([share, diagnostics, active]);
        var dialog = new ContentDialog { Title = c.Title, Content = panel, PrimaryButtonText = c.SignIn, CloseButtonText = c.Dismiss, DefaultButton = ContentDialogButton.Primary };
        return (dialog, result => new(share.IsChecked == true, diagnostics.IsChecked == true, active.IsChecked == true, result == ContentDialogResult.Primary, record == null ? null : record.IsChecked == true));
    }

    // never pre-ticked: that isn't consent
    static CheckBox Box(string text, string? caption = null)
    {
        var label = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } } };
        if (caption != null) label.Children.Add(new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, Classes = { "Caption" } });
        var box = new CheckBox { IsChecked = false, Content = label };
        AutomationProperties.SetName(box, text);
        return box;
    }

    static async Task<bool?> AskActiveCheckAsync() => await AskAsync(ActiveCheckDialog()) is { } r ? r == ContentDialogResult.Primary : null;

    public static ContentDialog ActiveCheckDialog() => new()
    {
        Title = "Anonymous daily check",
        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "Once a day SCSKiller can tell our server that an install is active, with its version and GPU vendor and no identifier. "
                        + "This helps us count active installs so we can size our servers. It's off until you turn it on.",
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock { Text = "Change it any time in Settings.", TextWrapping = TextWrapping.Wrap, Classes = { "Caption" } },
            },
        },
        PrimaryButtonText = "Turn it on", CloseButtonText = "Keep it off", DefaultButton = ContentDialogButton.None,   // no nudge either way
    };

    static async Task<TraversalMode?> AskTraversalAsync() => await AskAsync(TraversalDialog(TraversalFix.LowVram(Host.Core.Vendor.Gpu))) is { } r
        ? r == ContentDialogResult.Primary ? TraversalMode.All : TraversalMode.Off : null;

    /// <summary>Primary: all games, Keep it off or Esc: off.</summary>
    public static ContentDialog TraversalDialog(bool? lowVram)
    {
        var panel = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = TraversalFix.AskIntro, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = TraversalFix.AskBody, TextWrapping = TextWrapping.Wrap } } };
        panel.Children.Add(lowVram == true
            ? new TextBlock { Text = TraversalFix.LowVramWarning, TextWrapping = TextWrapping.Wrap, [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("WarnBrush") }
            : new TextBlock { Text = TraversalFix.VramLine, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = TraversalFix.AskFooter, TextWrapping = TextWrapping.Wrap, Classes = { "Caption" } });
        return new()
        {
            Title = TraversalFix.Title, Content = panel, PrimaryButtonText = TraversalFix.AskAll,
            CloseButtonText = TraversalFix.AskNotNow, DefaultButton = lowVram == true ? ContentDialogButton.Close : ContentDialogButton.None,
        };
    }

    static bool askingOldPlans;

    /// <summary>Before a warm (<see cref="ScsKiller.OldPlansQuestion"/>): Delete and compile true, Keep it, Enter or Esc false, null when
    /// it wasn't shown or closed unanswered.</summary>
    public static Task<bool?> AskBeforeWarmAsync((string Title, string Text, bool Compile) n, CancellationToken close) =>
        AskAsync(() => OldPlansDialog(n), r => r == ContentDialogResult.Primary, close);

    internal static ContentDialog CombosDialog((string Title, string Text, bool Few) n) => new()
    {
        Title = n.Title, Content = new TextBlock { Text = n.Text, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
        PrimaryButtonText = "Compile all, up to about 3 GB", SecondaryButtonText = "Skip those over 1,000", DefaultButton = n.Few ? ContentDialogButton.Secondary : ContentDialogButton.Primary,
    };

    /// <summary>While a compile waits (<see cref="ScsKiller.CombosQuestion"/>): true leaves them out, false compiles up to the limit,
    /// null when it wasn't shown or closed unanswered.</summary>
    public static Task<bool?> AskCombosAsync((string Title, string Text, bool Few) n, CancellationToken close) =>
        AskAsync(() => CombosDialog(n), r => r switch { ContentDialogResult.Primary => false, ContentDialogResult.Secondary => true, _ => null }, close);

    static Task<bool?> AskAsync(Func<ContentDialog> make, Func<ContentDialogResult, bool?> read, CancellationToken close)
    {
        var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Host.Ui.TryEnqueue(async () =>
        {
            try
            {
                if (close.IsCancellationRequested || !App.Main.IsVisible || App.Main.WindowState == WindowState.Minimized)
                {
                    answer.TrySetResult(null);
                    return;
                }
                var dialog = make();
                using (close.Register(() => Host.Ui.TryEnqueue(dialog.Hide)))
                {
                    // a dialog open at the start, such as What's new, shows first: the wait for an answer runs meanwhile
                    var shown = App.Main.TryShowDialog(dialog);
                    while (shown == null && !close.IsCancellationRequested)
                    {
                        await Task.Delay(250);
                        if (!close.IsCancellationRequested) shown = App.Main.TryShowDialog(dialog);
                    }
                    dialogShown |= shown != null;
                    answer.TrySetResult(shown != null && await shown is var r && !close.IsCancellationRequested ? read(r) : null);   // Hide also ends it as None
                }
            }
            catch (Exception e) { answer.TrySetException(e); }
        })) answer.TrySetResult(null);
        return answer.Task;
    }

    /// <summary>A game with a lot of cache of its earlier versions (<see cref="ScsKiller.OldPlansNotice"/>), asked once: Delete takes
    /// those folders. Keep it or Esc keeps them.</summary>
    public static async Task AskOldPlansAsync(ScsKiller k)
    {
        if (askingOldPlans) return;
        askingOldPlans = true;
        try
        {
            var (id, notice) = await Task.Run(() => k.Games.Select(s => (s.Game.Id, k.OldPlansNotice(s.Game.Id))).FirstOrDefault(a => a.Item2 != null));
            if (notice is not { } n || await TryShowAsync(OldPlansDialog(n)) is not { } result) return;   // another dialog is open: asked again later
            var clear = result == ContentDialogResult.Primary;
            await Task.Run(() => k.OldPlansAnswered(id, keep: !clear));
            if (!clear) return;
            string? error;
            try { error = await Task.Run(() => k.DeleteOrphanedD3DSCache(id)) > 0 ? null : "No earlier versions' shader cache could be deleted."; }
            catch (Exception e) { error = e.Message; }
            if (error != null) await TryShowAsync(new ContentDialog { Title = "Couldn't clear the cache", Content = error, CloseButtonText = "OK" });
        }
        finally { askingOldPlans = false; }
    }

    public static ContentDialog OldPlansDialog((string Title, string Text, bool Compile) n) => new()
    {
        Title = n.Title, Content = new TextBlock { Text = n.Text, TextWrapping = TextWrapping.Wrap },
        PrimaryButtonText = n.Compile ? ScsKiller.OldPlansClear : ScsKiller.OldVersionsClear, CloseButtonText = ScsKiller.OldPlansKeep, DefaultButton = ContentDialogButton.Close,
    };

    static async Task<bool?> AskDiagnosticsAsync() => await AskAsync(new ContentDialog
    {
        Title = "Share diagnostics to help fix problems?",
        Content = "When a compile fails, send its error codes, once per compile. You can change this in Settings.",
        PrimaryButtonText = "Share diagnostics", CloseButtonText = "No thanks", DefaultButton = ContentDialogButton.Close,
    }) is { } r ? r == ContentDialogResult.Primary : null;
}
