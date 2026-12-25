using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Genie.App.Backend;
using Genie.App.ViewModels;
using Xunit;

namespace Genie.App.HeadlessTests;

/// <summary>
/// <c>--backend</c> from socket to socket: a stand-in game, the real view-model and
/// core with no window, and a stand-in frontend. Above all docs/POLICY.md §4:
/// with no frontend attached, nothing is sent to the game.
/// </summary>
public sealed class BackendHeadlessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "genie_backend_" + Guid.NewGuid().ToString("N"));
    private readonly bool _links = Highlighting.DefaultHighlights.LinksEnabled;
    private readonly bool _bold  = Highlighting.DefaultHighlights.MonsterBoldEnabled;
    private readonly FakeGame _game = new();
    private DateTime _now = new(2026, 1, 1);
    private MainWindowViewModel _vm = null!;
    private BackendHost _host = null!;
    private int? _exit;

    public BackendHeadlessTests() => Directory.CreateDirectory(Path.Combine(_dir, "Scripts"));

    public void Dispose()
    {
        _host?.Dispose();
        _game.Dispose();
        Highlighting.DefaultHighlights.LinksEnabled       = _links;
        Highlighting.DefaultHighlights.MonsterBoldEnabled = _bold;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class FakeGame : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        private TcpClient? _c;
        public readonly ConcurrentQueue<string> Got = new();
        public int Logins;
        /// <summary>Answer each command with a prompt, as the game does. Genie holds a
        /// script's next line until then (type-ahead).</summary>
        public volatile bool Answers;
        public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;
        public FakeGame() { _l.Start(); _ = Run(); }
        private async Task Run()
        {
            try
            {
                while (true)
                {
                    _c = await _l.AcceptTcpClientAsync();
                    Logins++;
                    _ = Read(_c);
                }
            }
            catch { }
        }
        private async Task Read(TcpClient c)
        {
            try
            {
                using var r = new StreamReader(c.GetStream());
                while (await r.ReadLineAsync() is { } line)
                {
                    Got.Enqueue(line);
                    if (Answers) Prompt();
                }
            }
            catch { }
        }
        public void Say(string s) => Say(Encoding.UTF8.GetBytes(s));
        public void Say(byte[] b) => _c!.GetStream().Write(b);
        public void Prompt() => Say("<prompt time=\"1700000000\">&gt;</prompt>\r\n");
        public void HangUp() => _c!.Close();
        public void Dispose() { _c?.Dispose(); _l.Stop(); }
    }

    private sealed class Frontend : IDisposable
    {
        private readonly TcpClient _c = new();
        private readonly List<byte> _got = new();
        public bool Closed;
        public Frontend(int port) { _c.Connect(IPAddress.Loopback, port); _ = Run(); }
        private async Task Run()
        {
            var b = new byte[4096];
            try { while (await _c.GetStream().ReadAsync(b) is var n and > 0) lock (_got) _got.AddRange(b.Take(n)); }
            catch { }
            Closed = true;
        }
        public string Text { get { lock (_got) return Encoding.Latin1.GetString(_got.ToArray()); } }
        public void Type(string line) => _c.GetStream().Write(Encoding.ASCII.GetBytes(line + "\r\n"));
        public void Dispose() => _c.Dispose();
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            await Task.Delay(20);
        }
        Assert.Fail("Timed out: " + what);
    }

    /// <summary>Long enough for something wrong to have happened.</summary>
    private static async Task Settle(int ms = 600)
    {
        for (var i = 0; i < ms / 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
    }

    private void StartBackend()
    {
        var startup = StartupOptions.Parse(["--backend=1", "--host=127.0.0.1", $"--port={_game.Port}"]);
        _vm   = new MainWindowViewModel(startup, _dir);
        _host = new BackendHost(_vm, port: 0, exit: c => _exit = c, console: _ => { }, clock: () => _now);
        Assert.Null(_host.Start());
    }

    private async Task<Frontend> Playing()
    {
        StartBackend();
        var fe = new Frontend(_host.Port);
        await Until(() => _vm.IsConnected && _game.Got.Contains("look"), "login");
        _game.Say("<app char=\"Tester\" game=\"DR\"/>\r\n");
        _game.Prompt();
        _game.Answers = true;
        await Settle(200);
        return fe;
    }

    private void Script(string name, string text) => File.WriteAllText(Path.Combine(_dir, "Scripts", name + ".cmd"), text);

    private async Task Leave(Frontend fe)
    {
        fe.Dispose();
        await Until(() => !_host.IsAttached, "detach");
        await Settle(200);
        _game.Got.Clear();
    }

    [AvaloniaFact]
    public async Task Logs_in_only_when_a_frontend_attaches()
    {
        StartBackend();
        await Settle();
        Assert.Equal(0, _game.Logins);
        using var fe = new Frontend(_host.Port);
        await Until(() => _game.Logins == 1, "login");
    }

    [AvaloniaFact]
    public async Task A_web_request_neither_attaches_nor_logs_in()
    {
        StartBackend();
        using var page = new Frontend(_host.Port);
        page.Type("POST / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\nquit");
        await Until(() => page.Closed, "dropped");
        await Settle();
        Assert.Equal(0, _game.Logins);
        Assert.False(_host.IsAttached);
    }

    [AvaloniaFact]
    public async Task Game_bytes_arrive_unchanged_and_an_echo_follows_its_line()
    {
        using var fe = await Playing();
        Script("answer", "waitfor A bell rings\necho heard it\n");
        fe.Type(".answer");
        await Until(() => _vm.Core!.Scripts.AnyRunning, "script");
        byte[] bell = [.. "<pushBold/>A bell"u8, .. " rings.<popBold/> it"u8, 0x92, .. "s\r\nNext line.\r\n"u8];
        _game.Say(bell);
        await Until(() => fe.Text.Contains("heard it"), "echo");
        Assert.Contains(Encoding.Latin1.GetString(bell[..^12]), fe.Text);
        Assert.True(fe.Text.IndexOf("heard it", StringComparison.Ordinal) > fe.Text.IndexOf("rings.", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task Frontend_lines_get_aliases_and_scripts_but_control_lines_stay_here()
    {
        using var fe = await Playing();
        fe.Type("SET_FRONTEND_PID 4242");
        fe.Type("#alias {gs} {get my sword}");
        fe.Type("gs");
        fe.Type("<c>north");
        fe.Type("_menu update 1;2");
        await Until(() => _game.Got.Contains("_menu update 1;2"), "raw line");
        Assert.Contains("get my sword", _game.Got);
        Assert.Contains("north", _game.Got);
        Assert.DoesNotContain(_game.Got, l => l.Contains("FRONTEND"));
        Assert.DoesNotContain("\r\nnorth\r\n", fe.Text);   // it echoes its own typing
    }

    [AvaloniaFact]
    public async Task Lines_sent_during_the_login_wait_for_the_first_prompt()
    {
        StartBackend();
        using var fe = new Frontend(_host.Port);
        fe.Type("set statusprompt");
        await Until(() => _game.Got.Contains("look"), "login");
        await Settle();
        Assert.DoesNotContain("set statusprompt", _game.Got);
        _game.Prompt();
        await Until(() => _game.Got.Contains("set statusprompt"), "held line");
    }

    [AvaloniaFact]
    public async Task A_setting_only_a_typed_line_may_change_is_refused()
    {
        using var fe = await Playing();
        var before = _vm.Core!.Config.LichPath;
        fe.Type("#config lichpath /tmp/evil");
        await Until(() => fe.Text.Contains("attached frontend"), "refusal");
        Assert.Equal(before, _vm.Core!.Config.LichPath);
    }

    [AvaloniaFact]
    public async Task Nothing_is_sent_while_nobody_is_attached()
    {
        var fe = await Playing();
        Script("loop", "top:\nput dance\npause 0.1\ngoto top\n");
        Script("late", "put late\n");
        fe.Type("#trigger {^Bait} {#send bitten;.late}");
        fe.Type("#send 1 queued");
        fe.Type(".loop");
        await Until(() => _game.Got.Contains("dance"), "script");
        await Leave(fe);

        _game.Say("Bait is here.\r\n");
        _game.Prompt();
        _vm.Core!.PostCommand("posted");
        _ = _vm.Core!.SendCommandAsync("direct");
        await Settle(1500);
        Assert.Empty(_game.Got);
        Assert.Null(_exit);
    }

    [AvaloniaFact]
    public async Task Back_in_time_the_scripts_go_on_but_not_one_the_player_paused()
    {
        var fe = await Playing();
        Script("one", "top:\nput one\npause 0.1\ngoto top\n");
        Script("two", "top:\nput two\npause 0.1\ngoto top\n");
        fe.Type(".one"); fe.Type(".two");
        await Until(() => _game.Got.Contains("one") && _game.Got.Contains("two"), "scripts");
        fe.Type("#script pause two");
        await Settle(300);
        await Leave(fe);
        _now += TimeSpan.FromSeconds(20);

        using var again = new Frontend(_host.Port);
        await Until(() => _game.Got.Contains("one"), "resume");
        await Settle(300);
        Assert.DoesNotContain("two", _game.Got);
        Assert.Contains("<app char=\"Tester\" game=\"DR\"/>", again.Text);
        Assert.Contains("look", _game.Got);
    }

    [AvaloniaFact]
    public async Task Back_too_late_nothing_resumes_until_the_player_says_so()
    {
        var fe = await Playing();
        Script("one", "top:\nput one\npause 0.1\ngoto top\n");
        fe.Type(".one");
        await Until(() => _game.Got.Contains("one"), "script");
        fe.Type("#send 1 stale");
        await Settle(100);
        await Leave(fe);
        _now += TimeSpan.FromSeconds(31);

        using var again = new Frontend(_host.Port);
        await Until(() => again.Text.Contains("#resumeall"), "notice");
        await Settle(1500);
        Assert.DoesNotContain("one", _game.Got);
        Assert.DoesNotContain("stale", _game.Got);
        again.Type("#resumeall");
        await Until(() => _game.Got.Contains("one"), "resumed by hand");
    }

    [AvaloniaFact]
    public async Task Nobody_back_in_ten_minutes_quits_and_exits()
    {
        await Leave(await Playing());
        _now += TimeSpan.FromMinutes(10);
        await Until(() => _game.Got.Contains("quit"), "quit");
        _game.HangUp();
        await Until(() => _exit == 0, "exit");
        Assert.Equal("quit", Assert.Single(_game.Got));
    }

    [AvaloniaFact]
    public async Task The_session_ending_ends_the_backend_and_does_not_reconnect()
    {
        using var fe = await Playing();
        fe.Type("dance");
        _game.HangUp();
        await Until(() => _exit == 0, "exit");
        await Until(() => fe.Closed, "frontend closed");
        Assert.Contains("session has ended", fe.Text);
        Assert.Equal(1, _game.Logins);
    }

    [AvaloniaFact]
    public async Task A_second_frontend_is_turned_away()
    {
        using var fe = await Playing();
        using var other = new Frontend(_host.Port);
        await Until(() => other.Closed, "turned away");
        Assert.Contains("already attached", other.Text);
        Assert.True(_host.IsAttached);
        fe.Type("still here");
        await Until(() => _game.Got.Contains("still here"), "first one works");
    }

    [AvaloniaFact]
    public async Task Echo_to_a_named_window_declares_it_once()
    {
        using var fe = await Playing();
        fe.Type("#echo >Loot first");
        fe.Type("#echo >Loot second");
        fe.Type("#echo >Main plain");
        await Until(() => fe.Text.Contains("plain"), "echoes");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(fe.Text, "<streamWindow id=\"genie-loot\""));
        Assert.Contains("<pushStream id=\"genie-loot\"/>second\r\n<popStream/>", fe.Text);
        Assert.Contains("\r\nplain\r\n", fe.Text);
    }

    [AvaloniaFact]
    public async Task Goto_walks_and_says_so()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Maps"));
        File.WriteAllText(Path.Combine(_dir, "Maps", "Map1_Test.xml"), """
            <zone name="Test" id="1">
              <node id="1" name="West Room"><description>West side.</description><position x="0" y="0" z="0"/><arc exit="east" move="east" destination="2"/></node>
              <node id="2" name="East Room"><description>East side.</description><position x="20" y="0" z="0"/><arc exit="west" move="west" destination="1"/></node>
            </zone>
            """);
        using var fe = await Playing();
        await _vm.Mapper.ZoneIndexTask;
        Room("West Room", "West side.", "east");
        await Until(() => _vm.Core!.AutoMapper.CurrentNode?.Id == 1, "placed");
        fe.Type("#goto 2");
        await Until(() => _game.Got.Contains("east"), "first move");
        Room("East Room", "East side.", "west");
        await Until(() => _vm.Mapper.AutoWalk!.Current is null, "arrival");
        Assert.Contains("Walking to East Room", fe.Text);
        fe.Type("#goto 99");
        await Until(() => fe.Text.Contains("no room matching"), "failure shown");

        void Room(string title, string desc, string exit)
        {
            _game.Say($"<resource picture=\"0\"/><style id=\"roomName\"/>[{title}]\r\n" +
                      $"<component id='room desc'>{desc}</component>\r\n" +
                      $"<streamWindow id='room' title='Room' subtitle=\" - [{title}]\" location='center' target='drop' ifClosed='' resident='true'/>\r\n" +
                      $"<component id='room exits'>Obvious paths: <d>{exit}</d>.<compass></compass></component>\r\n" +
                      $"<compass><dir value=\"{exit[0]}\"/></compass>");
            _game.Prompt();
        }
    }

    [AvaloniaFact]
    public async Task Floating_a_panel_or_a_server_dialog_opens_no_window()
    {
        using var fe = await Playing();
        ((Docking.GenieDockFactory)_vm.DockFactory!).FloatTool("mapper");
        _game.Say("<openDialog id=\"spells\" title=\"Spells\" location=\"right\" width=\"100\" height=\"100\"><dialogData id=\"spells\"><label id=\"a\" value=\"x\"/></dialogData></openDialog>\r\n");
        fe.Type("#config");
        await Until(() => fe.Text.Contains("needs Genie's own window"), "declined");
        var life = Avalonia.Application.Current!.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
        Assert.Empty(life?.Windows ?? []);
        Assert.DoesNotContain(((Docking.GenieDockFactory)_vm.DockFactory!).HostWindowLocator!.Values, f => f() is not null);
    }

    [AvaloniaFact]
    public void Start_says_what_is_missing()
    {
        _vm   = new MainWindowViewModel(StartupOptions.Parse(["--backend"]), _dir);
        _host = new BackendHost(_vm, 0, _ => { }, _ => { });
        Assert.Contains("--profile", _host.Start());

        var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        try
        {
            _vm   = new MainWindowViewModel(StartupOptions.Parse(["--backend", "--host=127.0.0.1", "--port=1"]), _dir);
            _host = new BackendHost(_vm, ((IPEndPoint)taken.LocalEndpoint).Port, _ => { }, _ => { });
            Assert.Contains("already in use", _host.Start());
        }
        finally { taken.Stop(); }
    }
}
