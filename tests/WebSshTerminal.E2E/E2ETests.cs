using System.Net.WebSockets;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace WebSshTerminal.E2E;

[CollectionDefinition("e2e")]
public sealed class E2ECollection : ICollectionFixture<Fixture>;

[Collection("e2e")]
public sealed class E2ETests(Fixture fx)
{
    private async Task<(IBrowserContext Ctx, IPage Page)> LoginAsync(string user, string password, int w = 1280, int h = 800)
    {
        var ctx = await fx.NewContextAsync(w, h);
        var page = await ctx.NewPageAsync();
        await fx.LoginAsync(page, user, password);
        await Waits.UrlAsync(page, u => !u.Contains("/login", StringComparison.Ordinal));
        return (ctx, page);
    }

    private static async Task<string> TerminalText(IPage page) => await page.Locator(".xterm-rows").InnerTextAsync();

    private static async Task WaitForTerminal(IPage page, string text, int ms = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        string last = "";
        while (DateTime.UtcNow < deadline)
        {
            last = await TerminalText(page);
            if (last.Contains(text, StringComparison.Ordinal)) return;
            await Task.Delay(200);
        }
        Assert.Fail($"No ha aparegut «{text}» al terminal. Contingut: {last[..Math.Min(400, last.Length)]}");
    }

    private static async Task Type(IPage page, string command)
    {
        await page.Locator("#terminal").ClickAsync();
        await page.Keyboard.TypeAsync(command);
        await page.Keyboard.PressAsync("Enter");
    }

    // Els controls viuen al calaix de la dreta: si no està fixat, s'obre amb «Menú» abans de fer clic.
    private static async Task Control(IPage page, string selector)
    {
        if (await page.Locator("#btn-menu").IsVisibleAsync()) // sense fixar
        {
            // Si s'està tancant (animació de lliscament), espera que acabi abans de tornar-lo a obrir.
            await Assertions.Expect(page.Locator("#terminal-drawer:popover-open")).ToHaveCountAsync(0);
            await page.ClickAsync("#btn-menu");
            await Assertions.Expect(page.Locator("#terminal-drawer .Drawer-sheet")).ToBeInViewportAsync(new() { Ratio = 1 });
        }
        await page.ClickAsync(selector);
    }

    private static async Task NewSession(IPage page)
    {
        await page.GotoAsync("/terminal");
        await Control(page, "#btn-new");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync("Connectat", new() { Timeout = 30000 });
        await WaitForTerminal(page, "bash*");
    }

    [Fact]
    public async Task Login_errors_are_announced_and_logout_works()
    {
        var ctx = await fx.NewContextAsync();
        var page = await ctx.NewPageAsync();
        await fx.LoginAsync(page, "alice-web", "contrasenya-incorrecta");
        await Assertions.Expect(page.Locator("[role=alert]")).ToBeVisibleAsync();

        await fx.LoginAsync(page, "alice-web", fx.AlicePassword);
        await Waits.UrlAsync(page, u => !u.Contains("/login", StringComparison.Ordinal));
        await page.ClickAsync("button:text('Surt')");
        await Waits.UrlAsync(page, u => u.EndsWith("/login", StringComparison.Ordinal));
        await page.GotoAsync("/terminal");
        await Waits.UrlAsync(page, u => u.Contains("/login", StringComparison.Ordinal)); // sense sessió no s'hi pot entrar
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Terminal_runs_commands_resizes_and_reattaches_tmux()
    {
        var (ctx, page) = await LoginAsync("alice-web", fx.AlicePassword);
        await NewSession(page);

        await Type(page, "printf 'user-%s\\n' \"$(whoami)\"");
        await WaitForTerminal(page, "user-alice");

        await Type(page, "export MARK=e2e-persist");
        await page.SetViewportSizeAsync(700, 800);
        await Task.Delay(800);
        await Type(page, "printf 'cols-%s\\n' \"$(stty size | cut -d' ' -f2)\"");
        var text = await WaitForTerminalMatch(page, new Regex(@"cols-(\d+)"));
        Assert.True(int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) < 100, "El resize no ha arribat al PTY");

        await Control(page, "#btn-disconnect");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync("Desconnectat");
        await Control(page, "#btn-connect");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync("Connectat", new() { Timeout = 30000 });
        await WaitForTerminal(page, "bash*");
        await Type(page, "printf 'got-%s\\n' \"$MARK\"");
        await WaitForTerminal(page, "got-e2e-persist");

        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "terminal-wide.png") });
        await ctx.CloseAsync();
    }

    private static async Task<string> WaitForTerminalMatch(IPage page, Regex re)
    {
        for (var i = 0; i < 100; i++)
        {
            var m = re.Matches(await TerminalText(page));
            if (m.Count > 0) return m[^1].Groups[1].Value;
            await Task.Delay(200);
        }
        Assert.Fail("No ha aparegut el patró esperat");
        return "";
    }

    [Fact]
    public async Task Users_are_isolated_from_each_other_and_from_admin_pages()
    {
        var (aliceCtx, alice) = await LoginAsync("alice-web", fx.AlicePassword);
        await NewSession(alice);
        var aliceId = (await alice.Locator("#session-select").InputValueAsync());

        var (bobCtx, bob) = await LoginAsync("bob-web", fx.BobPassword);
        await bob.GotoAsync("/terminal");

        // Bob no veu la sessió d'Alice a l'API...
        var list = await bob.EvaluateAsync<string>("() => fetch('/api/sessions', { credentials: 'same-origin' }).then(r => r.text())");
        Assert.DoesNotContain(aliceId, list, StringComparison.Ordinal);
        // ...ni pot tancar-la...
        var delStatus = await bob.EvaluateAsync<int>($"() => fetch('/api/sessions/{aliceId}', {{ method: 'DELETE', headers: {{ 'X-Requested-With': 'WebSsh' }}, credentials: 'same-origin' }}).then(r => r.status)");
        Assert.Equal(404, delStatus);
        // ...ni connectar-s'hi des del navegador.
        var outcome = await bob.EvaluateAsync<string>($@"() => new Promise(r => {{
            const ws = new WebSocket('wss://' + location.host + '/ws/terminal/{aliceId}');
            ws.onopen = () => {{ ws.close(); r('open'); }};
            ws.onerror = () => r('refused');
        }})");
        Assert.Equal("refused", outcome);

        // Ni Bob ni Alice són administradors.
        await bob.GotoAsync("/admin/users");
        Assert.Contains("/denied", bob.Url, StringComparison.Ordinal);
        await aliceCtx.CloseAsync();
        await bobCtx.CloseAsync();
    }

    [Fact]
    public async Task Websocket_from_a_foreign_origin_is_refused()
    {
        var (ctx, page) = await LoginAsync("alice-web", fx.AlicePassword);
        await NewSession(page);
        var id = await page.Locator("#session-select").InputValueAsync();
        var cookies = await ctx.CookiesAsync();
        var cookie = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
        var proxy = Environment.GetEnvironmentVariable("PROXY_HOST") ?? "nginx";

        async Task<string> TryConnect(string? origin)
        {
            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            ws.Options.SetRequestHeader("Cookie", cookie);
            if (origin is not null) ws.Options.SetRequestHeader("Origin", origin);
            try
            {
                await ws.ConnectAsync(new Uri($"wss://{proxy}:8443/ws/terminal/{id}"), CancellationToken.None);
                return "open";
            }
            catch (WebSocketException) { return "refused"; }
        }

        Assert.Equal("refused", await TryConnect("https://evil.example"));
        Assert.Equal("refused", await TryConnect(null));
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Sftp_upload_overwrite_confirmation_and_download()
    {
        var (ctx, page) = await LoginAsync("alice-web", fx.AlicePassword);
        await page.GotoAsync("/terminal");
        // El panell de fitxers és amagat per defecte i s'obre amb el botó; el selector no pot sobresortir del panell.
        await Assertions.Expect(page.Locator("#files-panel")).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("#btn-files")).ToHaveAttributeAsync("aria-expanded", "false");
        await Control(page, "#btn-files");
        await Assertions.Expect(page.Locator("#files-panel")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#btn-files")).ToHaveAttributeAsync("aria-expanded", "true");
        var panel = (await page.Locator("#files-panel").BoundingBoxAsync())!;
        var input = (await page.Locator("#upload-file").BoundingBoxAsync())!;
        Assert.True(input.X + input.Width <= panel.X + panel.Width + 0.5, "El selector de fitxers sobresurt del panell");
        var name = $"e2e-{Guid.NewGuid():N}.txt";

        await page.SetInputFilesAsync("#upload-file", new FilePayload { Name = name, MimeType = "text/plain", Buffer = "contingut-e2e"u8.ToArray() });
        await Assertions.Expect(page.Locator("#files-status")).ToHaveTextAsync("Fitxer pujat.");
        await Assertions.Expect(page.Locator($"#files-list a:text-is('{name}')")).ToBeVisibleAsync();

        await page.SetInputFilesAsync("#upload-file", new FilePayload { Name = name, MimeType = "text/plain", Buffer = "segon"u8.ToArray() });
        await Assertions.Expect(page.Locator("#overwrite-box")).ToBeVisibleAsync();
        await page.ClickAsync("#btn-overwrite");
        await Assertions.Expect(page.Locator("#files-status")).ToHaveTextAsync("Fitxer pujat.");

        var download = await page.RunAndWaitForDownloadAsync(() => page.ClickAsync($"#files-list a:text-is('{name}')"));
        var path = await download.PathAsync();
        Assert.Equal("segon", await File.ReadAllTextAsync(path!));

        // Ruta invàlida: error accessible, sense efecte.
        await page.FillAsync("#files-path", "../bob");
        await page.ClickAsync("#btn-files-list");
        await Assertions.Expect(page.Locator("#files-status")).ToHaveTextAsync("Ruta no permesa.");
        await ctx.CloseAsync();
    }

    [Theory]
    [InlineData(1280, 800, "wide")]
    [InlineData(390, 844, "narrow")]
    public async Task Credit_links_and_keyboard_navigation_work_without_covering_the_terminal(int w, int h, string label)
    {
        var (ctx, page) = await LoginAsync("alice-web", fx.AlicePassword, w, h);
        await page.GotoAsync("/terminal");

        var credit = page.Locator("a.tuteapps-credit");
        await Assertions.Expect(credit).ToBeVisibleAsync();
        await Assertions.Expect(credit.Locator("img")).ToHaveAttributeAsync("alt", "TuteApps");
        await Assertions.Expect(credit).ToHaveAttributeAsync("aria-label", "Fet per TuteApps");
        // Un sol tooltip (el CSS): sense title, el navegador no n'afegeix un altre de natiu.
        Assert.Null(await credit.GetAttributeAsync("title"));
        Assert.Equal("\"Fet per TuteApps\"", await credit.EvaluateAsync<string>("e => getComputedStyle(e, '::after').content"));

        // Posició: a baix a la dreta del viewport i sense tapar el terminal.
        var box = (await credit.BoundingBoxAsync())!;
        Assert.True(box.X + box.Width > w - 40 && box.Y + box.Height > h - 40, "El crèdit ha d'estar a baix a la dreta");
        await page.EvaluateAsync("window.scrollTo(0, document.body.scrollHeight)");
        var term = (await page.Locator("#terminal").BoundingBoxAsync())!;
        var creditNow = (await credit.BoundingBoxAsync())!;
        var overlap = term.X < creditNow.X + creditNow.Width && term.X + term.Width > creditNow.X
                      && term.Y < creditNow.Y + creditNow.Height && term.Y + term.Height > creditNow.Y;
        Assert.False(overlap, "El crèdit tapa el terminal");

        // Barra inferior: fina, fixa, a tot l'ample, i el cos no queda darrere.
        var bar = (await page.Locator("footer.source-footer").BoundingBoxAsync())!;
        Assert.True(bar.Height <= 36, $"La barra inferior és massa alta: {bar.Height}px");
        Assert.True(bar.Y + bar.Height >= h - 1 && bar.Width >= w - 1, "La barra inferior ha de ser fixa a baix i a tot l'ample");
        var contentBox = (await page.Locator(".terminal-page").BoundingBoxAsync())!; // el contingut real; main té un coixí per quedar sota la barra
        Assert.True(contentBox.Y + contentBox.Height <= bar.Y + 1, "El cos queda darrere de la barra inferior");

        // Teclat: sense trampes. Amb «Tab mou el focus» es pot sortir del terminal fins al crèdit.
        await Control(page, "#btn-tabfocus");
        await page.Keyboard.PressAsync("Escape"); // tanca el calaix
        await Assertions.Expect(page.Locator("#btn-menu")).ToHaveAttributeAsync("aria-expanded", "false");
        await page.Locator("#terminal textarea").FocusAsync(); // pitjor cas: el focus és dins xterm
        // Teclat: es pot arribar al crèdit amb Tab i mostra el tooltip amb el focus.
        for (var i = 0; i < 60; i++)
        {
            await page.Keyboard.PressAsync("Tab");
            if (await credit.EvaluateAsync<bool>("e => e === document.activeElement")) break;
        }
        Assert.True(await credit.EvaluateAsync<bool>("e => e === document.activeElement"), "Tab no arriba al crèdit");
        await Task.Delay(400); // transició CSS del tooltip
        Assert.Equal("1", await credit.EvaluateAsync<string>("e => getComputedStyle(e, '::after').opacity"));

        // Enllaç al codi i a la llicència.
        await Assertions.Expect(page.Locator("footer a:text('Codi font')")).ToBeVisibleAsync();
        var licence = await page.Locator("footer a:text('Llicència AGPL-3.0')").GetAttributeAsync("href");
        Assert.EndsWith("/LICENSE", licence, StringComparison.Ordinal);

        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, $"terminal-{label}.png"), FullPage = true });
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Branding_is_applied_and_key_pages_render()
    {
        var ctx = await fx.NewContextAsync(1280, 800);
        var page = await ctx.NewPageAsync();

        // Pantalla d'accés: fons, símbol, color de marca i logotip carregats.
        await page.GotoAsync("/login");
        await Assertions.Expect(page.Locator("img.auth-symbol")).ToBeVisibleAsync();
        Assert.True(await page.Locator("img.auth-symbol").EvaluateAsync<bool>("i => i.complete && i.naturalWidth > 0"), "El símbol no ha carregat");
        Assert.Equal("#CC0000", (await page.EvaluateAsync<string>("() => getComputedStyle(document.documentElement).getPropertyValue('--brand')")).Trim());
        // Icona de la pestanya: enllaçada i servida sense autenticació (els navegadors la demanen abans de fer login).
        Assert.True(await page.Locator("link[rel=icon]").CountAsync() >= 1, "Falta el <link rel=icon>");
        Assert.Equal(200, await page.EvaluateAsync<int>("() => fetch('/favicon.ico').then(r => r.status)"));
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "ui-login.png") });

        await fx.LoginAsync(page, "admin", fx.AdminPassword);
        await page.GotoAsync("/");
        Assert.True(await page.Locator("img.brand-logo").EvaluateAsync<bool>("i => i.complete && i.naturalWidth > 0"), "El logotip de la barra no ha carregat");
        await Assertions.Expect(page.Locator("section.hero h1")).ToContainTextAsync("Hola, admin");
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "ui-home.png") });

        foreach (var (path, name) in new[] { ("/admin/users", "ui-users"), ("/admin/identities", "ui-identities"), ("/admin/logs", "ui-logs"), ("/account/mfa", "ui-mfa") })
        {
            await page.GotoAsync(path);
            await Assertions.Expect(page.Locator("main .card h1")).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, name + ".png") });
        }

        // MFA: en iniciar l'activació es mostra el QR (SVG en línia) i la clau manual com a alternativa.
        await page.GotoAsync("/account/mfa");
        var start = page.Locator("button:text('Activa el MFA')");
        if (await start.CountAsync() > 0) await start.ClickAsync();
        await Assertions.Expect(page.Locator("img#mfa-qr")).ToBeVisibleAsync();
        Assert.True(await page.Locator("img#mfa-qr").EvaluateAsync<bool>("i => i.complete && i.naturalWidth > 100"), "El QR no s'ha carregat");
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "ui-mfa-qr.png") });

        // Mòbil.
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync("/");
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "ui-home-mobile.png") });
        var overflow = await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > window.innerWidth + 1");
        Assert.False(overflow, "Hi ha desbordament horitzontal en mòbil");
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Drawer_opens_closes_and_can_be_pinned_and_the_wheel_scrolls_text_or_history()
    {
        var (ctx, page) = await LoginAsync("alice-web", fx.AlicePassword);
        await NewSession(page);
        var menu = page.Locator("#btn-menu");
        var drawer = page.Locator("#terminal-drawer");

        // Calaix sense fixar: s'obre a la dreta, és un diàleg modal i Esc el tanca tornant el focus a «Menú».
        await menu.ClickAsync();
        await Assertions.Expect(menu).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(drawer).ToHaveAttributeAsync("role", "dialog");
        await Assertions.Expect(drawer).ToHaveAttributeAsync("aria-modal", "true");
        await Assertions.Expect(page.Locator("#terminal-drawer .Drawer-sheet")).ToBeInViewportAsync(new() { Ratio = 1 });
        var sheet = (await page.Locator("#terminal-drawer .Drawer-sheet").BoundingBoxAsync())!;
        Assert.True(sheet.X + sheet.Width >= 1279, "El calaix ha d'aparèixer a la dreta");
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "terminal-drawer.png") });
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(menu).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(menu).ToBeFocusedAsync();
        Assert.False(await page.Locator(".terminal-main").EvaluateAsync<bool>("e => e.inert"), "El terminal ha de deixar de ser inert");

        // Clic fora (zona enfosquida) també el tanca.
        await menu.ClickAsync();
        await Assertions.Expect(page.Locator("#terminal-drawer .Drawer-sheet")).ToBeInViewportAsync(new() { Ratio = 1 });
        await page.Mouse.ClickAsync(100, 400);
        await Assertions.Expect(menu).ToHaveAttributeAsync("aria-expanded", "false");

        // Fixat: columna al costat del terminal, sense diàleg, «Menú» amagat; persisteix en recarregar.
        await Control(page, "#btn-pin");
        await Assertions.Expect(page.Locator("#btn-pin")).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(menu).ToBeHiddenAsync();
        Assert.Null(await drawer.GetAttributeAsync("role"));
        Assert.Null(await drawer.GetAttributeAsync("popover"));
        var term = (await page.Locator("#terminal").BoundingBoxAsync())!;
        var side = (await drawer.BoundingBoxAsync())!;
        Assert.True(side.X >= term.X + term.Width, "El calaix fixat ha de quedar a la dreta del terminal");
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "terminal-pinned.png") });
        await page.ReloadAsync();
        await Assertions.Expect(page.Locator("#btn-pin")).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(page.Locator("#btn-connect")).ToBeVisibleAsync();
        await page.ClickAsync("#btn-connect");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync("Connectat", new() { Timeout = 30000 });
        await WaitForTerminal(page, "bash*");

        // Scrollback: la sortida llarga deixa línies per sobre de la pantalla i la roda hi puja. En ràfages
        // més curtes que una pantalla, perquè tmux només emet l'última pantalla d'una ràfaga més llarga.
        await Type(page, "clear; for i in $(seq 1 200); do echo line-$i; [ $((i % 10)) = 0 ] && sleep 0.05; done");
        await WaitForTerminal(page, "line-200");
        // Barra vertical visible i amb un cursor més petit que la pista (hi ha contingut per sobre).
        var bar = page.Locator("#terminal .xterm-scrollable-element > .scrollbar.vertical");
        Assert.Equal("1", await bar.EvaluateAsync<string>("e => getComputedStyle(e).opacity"));
        var ratio = await bar.EvaluateAsync<double>("e => e.querySelector('.slider').getBoundingClientRect().height / e.getBoundingClientRect().height");
        Assert.True(ratio < 0.5, $"El cursor de la barra no indica scrollback (proporció {ratio})");
        var box = (await page.Locator("#terminal").BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
        for (var i = 0; i < 60 && !(await TerminalText(page)).Contains("line-100", StringComparison.Ordinal); i++)
            await page.Mouse.WheelAsync(0, -100);
        await WaitForTerminal(page, "line-100");
        for (var i = 0; i < 60 && !(await TerminalText(page)).Contains("line-200", StringComparison.Ordinal); i++)
            await page.Mouse.WheelAsync(0, 400);
        await WaitForTerminal(page, "line-200");

        // «clear» també esborra el scrollback del navegador (tmux no ho transmet; ho detecta el client).
        await Type(page, "clear");
        for (var i = 0; i < 25 && (await TerminalText(page)).Contains("line-", StringComparison.Ordinal); i++) await Task.Delay(200);
        await page.Mouse.MoveAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
        for (var i = 0; i < 10; i++) await page.Mouse.WheelAsync(0, -400);
        await Task.Delay(300);
        Assert.DoesNotContain("line-", await TerminalText(page), StringComparison.Ordinal);

        // Flag activat: la roda recorre l'historial d'ordres (fletxa amunt) en lloc del text.
        await Type(page, "echo hist-mark");
        await WaitForTerminal(page, "hist-mark");
        await page.ClickAsync("#btn-wheel");
        await Assertions.Expect(page.Locator("#btn-wheel")).ToHaveAttributeAsync("aria-pressed", "true");
        await page.Mouse.MoveAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
        await page.Mouse.WheelAsync(0, -100);
        await page.Locator("#terminal textarea").FocusAsync(); // el focus era al botó: Enter el tornaria a commutar
        await page.Keyboard.PressAsync("Enter");
        for (var i = 0; i < 50 && Regex.Count(await TerminalText(page), "hist-mark") < 4; i++) await Task.Delay(200);
        Assert.True(Regex.Count(await TerminalText(page), "hist-mark") >= 4, "La roda no ha recuperat l'ordre anterior");

        // Desfixar torna a mostrar «Menú».
        await page.ClickAsync("#btn-wheel");
        await page.ClickAsync("#btn-pin");
        await Assertions.Expect(menu).ToBeVisibleAsync();
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Terminal_fills_the_page_and_errors_go_to_the_bell_in_the_top_bar()
    {
        var (ctx, page) = await LoginAsync("alice-web", fx.AlicePassword);
        await page.GotoAsync("/terminal");

        // Sense barra pròpia: el terminal arriba fins al peu i «Menú» és a la barra superior.
        await Assertions.Expect(page.Locator("header.appbar #btn-menu")).ToBeVisibleAsync();
        var term = (await page.Locator("#terminal").BoundingBoxAsync())!;
        var foot = (await page.Locator("footer.source-footer").BoundingBoxAsync())!;
        var appbar = (await page.Locator("header.appbar").BoundingBoxAsync())!;
        Assert.True(foot.Y - (term.Y + term.Height) <= 24, $"El terminal no arriba fins al peu ({foot.Y - (term.Y + term.Height)}px)");
        // Ocupa l'ample i no s'encongeix en reajustar-se (bucle ResizeObserver ↔ fit si l'ample depèn del contingut).
        await Task.Delay(1500);
        var later = (await page.Locator("#terminal").BoundingBoxAsync())!;
        Assert.True(later.Width >= 1200, $"El terminal no ocupa l'ample de la pàgina ({later.Width}px)");
        Assert.True(term.Y - (appbar.Y + appbar.Height) <= 24, $"Queda espai buit sobre el terminal ({term.Y - (appbar.Y + appbar.Height)}px)");
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollHeight > window.innerHeight + 1"), "La pàgina del terminal no ha de fer scroll");

        // Sense errors no hi ha campana; un error la mostra al costat del nom, amb comptador i historial.
        var bell = page.Locator("header.appbar #btn-errors");
        await Assertions.Expect(bell).ToBeHiddenAsync();
        await page.EvaluateAsync("() => { document.getElementById('session-select').value = ''; }");
        await Control(page, "#btn-connect");
        await Assertions.Expect(bell).ToBeVisibleAsync();
        await Assertions.Expect(bell).ToHaveAttributeAsync("aria-label", "Errors: 1 missatge");
        await Assertions.Expect(page.Locator("#errors-count")).ToHaveTextAsync("1");
        await Assertions.Expect(page.Locator("#terminal-error")).ToHaveTextAsync("Tria o crea una sessió.");
        var who = (await page.Locator("header.appbar .who").BoundingBoxAsync())!;
        var bellBox = (await bell.BoundingBoxAsync())!;
        Assert.True(who.X - (bellBox.X + bellBox.Width) <= 24, "La campana ha d'estar al costat del nom");

        await bell.ClickAsync();
        await Assertions.Expect(page.Locator("#errors-panel")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#errors-list li")).ToContainTextAsync("Tria o crea una sessió.");
        await page.ScreenshotAsync(new() { Path = Path.Combine(Fixture.ResultsDir, "terminal-errors.png") });
        await page.ClickAsync("#btn-errors-clear");
        await Assertions.Expect(page.Locator("#errors-panel")).ToBeHiddenAsync();
        await Assertions.Expect(bell).ToBeHiddenAsync();
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Copy_the_visible_text_or_the_whole_history_since_the_last_clear()
    {
        var ctx = await fx.NewContextAsync();
        await ctx.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = Fixture.BaseUrl });
        var page = await ctx.NewPageAsync();
        await fx.LoginAsync(page, "alice-web", fx.AlicePassword);
        await Waits.UrlAsync(page, u => !u.Contains("/login", StringComparison.Ordinal));
        await NewSession(page);
        Assert.Equal(0, await page.Locator("#btn-paste").CountAsync()); // ja no hi ha botó d'enganxar

        // Ràfagues més curtes que una pantalla perquè totes les línies arribin al scrollback.
        await Type(page, "clear; for i in $(seq 1 120); do echo cp-$i; [ $((i % 10)) = 0 ] && sleep 0.05; done");
        await WaitForTerminal(page, "cp-120");
        static async Task<string> Clipboard(IPage p) => await p.EvaluateAsync<string>("() => navigator.clipboard.readText()");

        await Control(page, "#btn-copy-visible");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync(new Regex(@"^Copiat: \d+ línies$"));
        var visible = await Clipboard(page);
        Assert.Contains("cp-120", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("cp-1\n", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("bash*", visible, StringComparison.Ordinal); // sense la línia d'estat de tmux

        await Control(page, "#btn-copy-all");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync(new Regex(@"^Copiat: \d+ línies$"));
        var all = await Clipboard(page);
        Assert.Contains("cp-1\n", all, StringComparison.Ordinal);
        Assert.Contains("cp-120", all, StringComparison.Ordinal);
        Assert.DoesNotContain("bash*", all, StringComparison.Ordinal);
        Assert.True(all.Split('\n').Length > visible.Split('\n').Length, "L'historial ha de tenir més línies que el que es veu");

        // Després de «clear», l'historial comença de nou.
        await Type(page, "clear");
        for (var i = 0; i < 25 && (await TerminalText(page)).Contains("cp-", StringComparison.Ordinal); i++) await Task.Delay(200);
        await Type(page, "echo after-clear");
        await WaitForTerminal(page, "after-clear");
        await Control(page, "#btn-copy-all");
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync(new Regex(@"^Copiat: \d+ línies?$"));
        var afterClear = await Clipboard(page);
        Assert.Contains("after-clear", afterClear, StringComparison.Ordinal);
        Assert.DoesNotContain("cp-", afterClear, StringComparison.Ordinal);
        await ctx.CloseAsync();
    }

    [Fact]
    public async Task Right_click_copies_a_selection_and_pastes_when_nothing_is_selected()
    {
        var ctx = await fx.NewContextAsync();
        await ctx.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = Fixture.BaseUrl });
        var page = await ctx.NewPageAsync();
        await fx.LoginAsync(page, "alice-web", fx.AlicePassword);
        await Waits.UrlAsync(page, u => !u.Contains("/login", StringComparison.Ordinal));
        await NewSession(page);

        await Type(page, "printf 'copy-%s\\n' rightclick");
        await WaitForTerminal(page, "copy-rightclick");

        // Selecciona la paraula de la línia de sortida (la comanda ecoada no conté «copy-rightclick» seguit).
        var row = page.Locator(".xterm-rows > div").Filter(new() { HasTextString = "copy-rightclick" });
        // Per coordenades: xterm cobreix les files amb capes i Playwright esperaria indefinidament que l'element rebi el ratolí.
        var box = (await row.BoundingBoxAsync())!;
        await page.Mouse.DblClickAsync(box.X + 15, box.Y + (box.Height / 2));

        // Clic dret amb selecció: copia i buida la selecció.
        await page.Locator("#terminal").ClickAsync(new() { Button = MouseButton.Right });
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync("Copiat");
        Assert.Equal("copy-rightclick", await page.EvaluateAsync<string>("() => navigator.clipboard.readText()"));

        // Clic dret sense selecció: enganxa el porta-retalls a la shell (no s'executa: no hi ha Enter).
        await page.Locator("#terminal").ClickAsync(new() { Button = MouseButton.Right });
        await Assertions.Expect(page.Locator("#status")).ToHaveTextAsync("Enganxat");
        for (var i = 0; i < 50; i++)
        {
            if (Regex.Count(await TerminalText(page), "copy-rightclick") >= 2) break;
            await Task.Delay(200);
        }
        Assert.True(Regex.Count(await TerminalText(page), "copy-rightclick") >= 2,
            "El text enganxat no ha arribat a la shell");
        await ctx.CloseAsync();
    }
}