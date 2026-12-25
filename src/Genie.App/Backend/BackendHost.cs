using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Reactive;
using System.Reactive.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Threading;
using Genie.App.Services;
using Genie.App.ViewModels;
using Genie.Core;
using Genie.Core.Commanding;
using Genie.Core.Connection;
using Genie.Core.Events;

namespace Genie.App.Backend;

/// <summary>
/// <c>Genie5 --backend</c>: Genie behind another frontend. The same view-model that
/// drives the main window runs without one, so scripts, triggers, <c>#goto</c>,
/// the mapper, plugins, <c>#connect</c> and <c>#config</c> are the ones players
/// already have, and the attached frontend takes the window's place:
/// <list type="bullet">
///   <item>the game's lines go to it unchanged (<see cref="ServerLineTap"/>), so
///   Genie's gags, substitutes and highlights don't alter its display;</item>
///   <item>Genie's own output follows as the same kind of XML
///   (<see cref="FrontendMarkup"/>);</item>
///   <item>its lines are handled like Genie's command line, except that they
///   can't change the settings only a typed line may
///   (<see cref="Genie.Core.Config.GenieConfig.IsPlayerOnly"/>): Genie can't tell
///   a line the player typed there from one that frontend's own script sent.</item>
/// </list>
///
/// <para>It is an attended backend, not a background service (docs/POLICY.md §4).
/// Nothing is sent to the game while no frontend is attached
/// (<see cref="GenieCore.MaySend"/>); <see cref="BackendAttendance"/> has the rest
/// of the rules, and there is no automatic reconnect. The process ends with the
/// session.</para>
///
/// <para>Everything here runs on the UI thread unless it says otherwise.</para>
/// </summary>
internal sealed partial class BackendHost : IDisposable
{
    private readonly MainWindowViewModel _vm;
    private readonly FrontendListener    _listener;
    private readonly BackendAttendance     _attendance;
    private readonly Action<int>         _exit;
    private readonly Action<string>      _console;
    private readonly DispatcherTimer     _timer;

    private GenieCore? _core;
    private bool _closing;

    /// <summary>Lines the frontend sent while the login was still running. Some
    /// send setup commands the moment they attach.</summary>
    private readonly List<string> _early = new();
    private const int MaxEarly = 32;
    private volatile bool _loggingIn;

    /// <summary>Last typed line, so its echo isn't sent back: the frontend shows its own.</summary>
    private volatile string? _typed;

    /// <summary>The login tags a frontend that attaches later has missed, by name.</summary>
    private readonly ConcurrentDictionary<string, string> _identity = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _windows  = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _contents = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="exit">Ends the process with this exit code.</param>
    /// <param name="console">Shows a line to whoever started Genie, if anybody can see it.</param>
    public BackendHost(MainWindowViewModel vm, int port, Action<int> exit, Action<string> console,
                     Func<DateTime>? clock = null)
    {
        _vm         = vm;
        _exit       = exit;
        _console    = console;
        _attendance = new BackendAttendance(clock ?? (() => DateTime.UtcNow));
        _listener   = new FrontendListener(port);
        _timer      = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Apply(_attendance.Tick());
    }

    public int  Port       => _listener.Port;
    public bool IsAttached => _listener.IsAttached;

    /// <summary>Take the window's place and wait for a frontend. Returns what is
    /// wrong when it can't; nothing is listening then.</summary>
    public string? Start()
    {
        if (_vm.StartupConnectProblem() is { } problem) return problem;

        _listener.Attached     += () => Dispatcher.UIThread.Post(OnAttached);
        _listener.Detached     += () => Dispatcher.UIThread.Post(OnDetached);
        _listener.LineReceived += line => Dispatcher.UIThread.Post(() => OnLine(line));
        try { _listener.Start(); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return $"Port {_vm.Startup?.BackendPort} on this computer is already in use, perhaps by another Genie --backend. " +
                   "Close it, or pick another port with --backend=PORT.";
        }

        AnswerDialogs();
        _vm.Backend = this;
        _vm.GameText.SystemLineAdded += ShowSystemLine;
        _timer.Start();
        _console($"Genie is waiting for a frontend on 127.0.0.1:{Port}. It logs in when one attaches, " +
                 $"and closes if none does within {BackendAttendance.Limit.TotalMinutes:0} minutes.");
        return null;
    }

    // ── What the view-model tells us ─────────────────────────────────────────

    /// <summary>The core exists now, before its first connect.</summary>
    internal void AttachCore(GenieCore core)
    {
        _core = core;
        core.MaySend        = () => _listener.IsAttached;
        core.SkipFlagsProbe = true;
        core.ServerLines    = new ServerLineTap(OnServerLine);

        // On the game thread, in step with OnServerLine.
        core.ClassifiedEchoLine += (text, kind) =>
        {
            if (kind is EchoKind.Command && text == _typed) return;
            // The same display switches as Genie's own game window.
            var script = kind is EchoKind.ScriptCommand or EchoKind.ScriptEcho or EchoKind.Notice || text.StartsWith('[');
            if (script ? _vm.Display.ShowScriptText : _vm.Display.ShowEchoText)
                _listener.Send(FrontendMarkup.Line(text, mono: kind is EchoKind.Notice));
        };
        core.EchoStyledLine += (text, _, mono) =>
        {
            if (_vm.Display.ShowEchoText) _listener.Send(FrontendMarkup.Line(text, mono));
        };
        core.EchoToWindow += (text, window, _) => ToWindow(window, FrontendMarkup.Line(text));
        core.EchoLinkLine += (text, command, window) => ToWindow(window, FrontendMarkup.Link(text, command));
        core.ClearWindow  += window =>
        {
            if (StreamFor(window) is { } id) _listener.Send(FrontendMarkup.ClearStream(id));
        };
        core.WindowCommandRequested += (sub, window) =>
        {
            if (StreamFor(window) is not { } id) return;
            if (sub.Trim().Equals("clear", StringComparison.OrdinalIgnoreCase))
                _listener.Send(FrontendMarkup.ClearStream(id));
        };
        core.SetPluginWindow += (window, content) =>
        {
            // Genie's own panels (Experience, Active Spells, …): the frontend has its own.
            if (MainWindowViewModel.IsReservedWindow(window) || StreamFor(window) is not { } id) return;
            if (_contents.TryGetValue(id, out var shown) && shown == content) return;
            _contents[id] = content;
            _listener.Send(FrontendMarkup.ClearStream(id) + FrontendMarkup.InStream(id, FrontendMarkup.Line(content)));
        };

        _vm.Mapper.AutoWalk?.SessionChanges.Subscribe(ShowWalk);

        // The first prompt means the login is through and commands get answers.
        core.GameEvents.OfType<PromptEvent>().Subscribe(_ =>
        {
            if (_loggingIn) Dispatcher.UIThread.Post(LoginSettled);
        });
    }

    /// <summary>Whether a connect may go ahead: only for somebody who is there.</summary>
    internal bool MayConnect => _listener.IsAttached && !_closing;

    internal void OnConnecting()
    {
        _loggingIn = true;
        _identity.Clear();
    }

    internal void OnConnectFailed() => LoginSettled();

    /// <summary>The session is over (quit, server close, lost link): so is the backend.</summary>
    internal void OnSessionEnded() => Close("The game session has ended. Start Genie again to play on.");

    /// <summary>Run a <c>#goto</c> and show what the Mapper window would have
    /// said about it, which nobody sees here.</summary>
    internal void Goto(string destination)
    {
        _vm.Mapper.LoadStatus = "";
        _vm.Mapper.GotoByName(destination);
        if (!string.IsNullOrWhiteSpace(_vm.Mapper.LoadStatus))
            ShowSystemLine($"[mapper] {_vm.Mapper.LoadStatus}");
    }

    private Guid _walk;

    /// <summary>A walk's start and an end that isn't an arrival; the rooms in
    /// between show themselves.</summary>
    private void ShowWalk(AutoWalkSession? walk)
    {
        if (walk is null) return;
        if (walk.Id != _walk && walk.State is AutoWalkState.Active)
            ShowSystemLine($"[mapper] Walking to {walk.Destination.Title}, {walk.StepsTotal} moves. Any command stops it.");
        else if (walk.State is AutoWalkState.Cancelled)
            ShowSystemLine($"[mapper] Walk to {walk.Destination.Title} stopped. {walk.StatusMessage}");
        _walk = walk.Id;
    }

    // ── The frontend ─────────────────────────────────────────────────────────

    private void OnAttached()
    {
        if (!_listener.IsAttached) return;   // gone again before this ran
        Apply(_attendance.Attached());
    }

    private void OnDetached()
    {
        _console("The frontend detached.");
        Apply(_attendance.Detached());
    }

    private void Apply(AttendanceAction action)
    {
        switch (action)
        {
            case AttendanceAction.Begin:
                _console("Frontend attached. Logging in.");
                _ = _vm.RunStartupConnectAsync();
                break;

            case AttendanceAction.Hold:
                _early.Clear();
                _core?.HoldScripts();
                _vm.Mapper.AutoWalk?.Pause("no frontend attached");
                break;

            case AttendanceAction.Resume:
                Greet();
                _core?.ReleaseHeldScripts(resume: true);
                _vm.Mapper.AutoWalk?.Resume();
                break;

            case AttendanceAction.Abandon:
                Abandon();
                break;

            case AttendanceAction.Return:
                Abandon();
                Greet();
                ShowSystemLine("[backend] Scripts that were running are paused and walks were cancelled. " +
                               "Type #resumeall to go on with the scripts.");
                break;

            case AttendanceAction.Expire:
                Close("No frontend is attached.");
                break;
        }
    }

    private void Abandon()
    {
        _core?.ReleaseHeldScripts(resume: false);
        _vm.Mapper.AutoWalk?.Cancel("no frontend attached");
    }

    /// <summary>Bring a frontend that wasn't there for the login up to date.</summary>
    private void Greet()
    {
        _console("Frontend attached.");
        foreach (var tag in _identity.Values) _listener.Send(tag + "\r\n");
        foreach (var window in _windows.Values) _listener.Send(window);
        _contents.Clear();
        if (_vm.IsConnected && !_loggingIn) _ = _core?.SendCommandAsync("look");
    }

    private void OnLine(string line)
    {
        if (_closing) return;
        // How frontends introduce themselves to Lich, and the game's own line start.
        if (line.StartsWith("SET_FRONTEND_", StringComparison.Ordinal)) return;
        if (line.StartsWith("<c>", StringComparison.Ordinal)) line = line[3..];
        if (string.IsNullOrWhiteSpace(line)) return;

        // Genie's own commands work at any time (#connect after a failed login).
        var own = line.TrimStart()[0] is var c && c == (_core?.Config.CommandChar ?? '#');
        if (_loggingIn && !own)
        {
            if (_early.Count < MaxEarly) _early.Add(line);
            return;
        }
        Submit(line);
    }

    private void Submit(string line)
    {
        // Protocol lines ("_menu …") are the frontend's, not the player's: past
        // the aliases and the separator, as they are.
        if (line[0] == '_') { _core?.SendRawLine(line); return; }
        // Nothing to quit from (a login that failed): the player is done here.
        if (!_vm.IsConnected && GenieCore.IsDisconnectVerb(line)) { Close("Closing Genie."); return; }
        _typed = line;
        _vm.SubmitFromFrontend(line);
    }

    private void LoginSettled()
    {
        if (!_loggingIn) return;
        _loggingIn = false;
        var early = _early.ToArray();
        _early.Clear();
        foreach (var line in early) Submit(line);
    }

    // ── Output ───────────────────────────────────────────────────────────────

    [GeneratedRegex(@"<(settingsInfo|app|playerID|mode)\b[^<>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex IdentityTag();

    /// <summary>Game thread: one line of the game's, about to be parsed.</summary>
    private void OnServerLine(byte[] line)
    {
        _listener.Send(line);
        if (!_loggingIn || !line.AsSpan().Contains((byte)'<')) return;
        foreach (Match m in IdentityTag().Matches(Encoding.Latin1.GetString(line)))
            _identity[m.Groups[1].Value] = m.Value;
    }

    /// <summary>Genie's own messages: connecting, scripts, settings, errors.</summary>
    private void ShowSystemLine(string text)
    {
        if (_listener.IsAttached) _listener.Send(FrontendMarkup.Line(text));
        else _console(text);
    }

    private void ToWindow(string? window, string line)
    {
        if (StreamFor(window) is { } id) _listener.Send(FrontendMarkup.InStream(id, line));
        else if (_vm.Display.ShowEchoText) _listener.Send(line);
    }

    /// <summary>The stream a window name goes to, or null for the main window.
    /// The game's own streams keep their ids; Genie's other panels don't exist
    /// here, so text for them goes to the main window, as it does in Genie.</summary>
    private string? StreamFor(string? window)
    {
        var name = window?.Trim() ?? "";
        switch (name.ToLowerInvariant())
        {
            case "talk" or "whispers" or "thoughts" or "logons" or "death" or "combat" or "familiar"
                 or "assess" or "atmospherics" or "ooc" or "conversation" or "group":
                return name.ToLowerInvariant();
            case "log" or "itemlog":
                break;
            default:
                if (MainWindowViewModel.IsReservedWindow(name)) return null;
                break;
        }
        var id = FrontendMarkup.WindowId(name);
        var declaration = FrontendMarkup.DeclareWindow(id, name);
        if (_windows.TryAdd(id, declaration)) _listener.Send(declaration);
        return id;
    }

    // ── Dialogs nobody can see ───────────────────────────────────────────────

    /// <summary>Answer the view-model's questions the safe way instead of leaving
    /// them without a handler, which is an error.</summary>
    private void AnswerDialogs()
    {
        Decline(_vm.ShowConnectDialog, null);
        Decline(_vm.ShowConfigurationDialog, Unit.Default);
        Decline(_vm.ShowMapperSettingsDialog, Unit.Default);
        Decline(_vm.ShowLayoutSavePrompt, null);
        Decline(_vm.ConfirmLayoutOverwrite, false);
        Decline(_vm.ConfirmRemoteLichServer, false);
        _vm.ShowDisconnectNotice.RegisterHandler(ctx => ctx.SetOutput(Unit.Default));

        void Decline<TIn, TOut>(ReactiveUI.Interaction<TIn, TOut> question, TOut answer) =>
            question.RegisterHandler(ctx =>
            {
                ShowSystemLine("[backend] That needs Genie's own window. Start Genie without --backend for it.");
                ctx.SetOutput(answer);
            });
    }

    // ── The end ──────────────────────────────────────────────────────────────

    private async void Close(string why)
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        try
        {
            ShowSystemLine($"[backend] {why}");
            if (_vm.IsConnected && _core is { } core)
            {
                await core.QuitAsync();
                for (var i = 0; i < 30 && _vm.IsConnected; i++) await Task.Delay(100);
            }
            await _vm.CloseSessionForBackendAsync();
            await _listener.CloseClientAsync();
        }
        catch (Exception ex) { Diagnostics.ErrorLog.Log("Backend.Close", ex); }
        finally { Dispose(); _exit(0); }
    }

    public void Dispose()
    {
        _timer.Stop();
        _vm.GameText.SystemLineAdded -= ShowSystemLine;
        _listener.Dispose();
    }
}
