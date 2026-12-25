using System;
using System.Text;
using Genie.App;
using Genie.App.Backend;
using Xunit;

namespace Genie.App.Tests;

/// <summary>The parts of <c>--backend</c> that need no socket: the flag, the
/// attendance rules of docs/POLICY.md §4, and the markup sent to a frontend.</summary>
public class BackendRulesTests
{
    // ── The flag ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(new[] { "--backend" }, StartupOptions.DefaultBackendPort)]
    [InlineData(new[] { "--backend=9001" }, 9001)]
    [InlineData(new[] { "--backend", "9001" }, 9001)]
    [InlineData(new[] { "--backend", "--profile=Me" }, StartupOptions.DefaultBackendPort)]
    [InlineData(new[] { "--profile=Me", "--mode=proxy" }, null)]
    [InlineData(new string[0], null)]
    public void Backend_flag_gives_the_port(string[] args, int? port)
    {
        var o = StartupOptions.Parse(args);
        Assert.Equal(port, o.BackendPort);
        Assert.Equal(port is not null, o.IsBackend);
        Assert.Null(o.BackendProblem);
    }

    [Theory]
    [InlineData("--backend=abc")]
    [InlineData("--backend=0")]
    [InlineData("--backend=70000")]
    public void A_bad_port_is_a_problem_and_never_opens_the_window(string arg)
    {
        var o = StartupOptions.Parse([arg]);
        Assert.True(o.IsBackend);
        Assert.NotNull(o.BackendProblem);
    }

    // ── Attendance ───────────────────────────────────────────────────────────

    private DateTime _now = new(2026, 1, 1);
    private BackendAttendance New() => new(() => _now);
    private void Wait(double seconds) => _now += TimeSpan.FromSeconds(seconds);

    [Fact]
    public void The_limits_are_the_ones_the_policy_names()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), BackendAttendance.Grace);
        Assert.Equal(TimeSpan.FromMinutes(10), BackendAttendance.Limit);
    }

    [Fact]
    public void Login_waits_for_the_first_frontend_and_gives_up_after_the_limit()
    {
        var a = New();
        Wait(599); Assert.Equal(AttendanceAction.None, a.Tick());
        Wait(1);   Assert.Equal(AttendanceAction.Expire, a.Tick());
        Assert.Equal(AttendanceAction.None, a.Tick());
        Assert.Equal(AttendanceAction.None, a.Attached());

        a = New();
        Assert.Equal(AttendanceAction.Begin, a.Attached());
        Wait(100_000);
        Assert.Equal(AttendanceAction.None, a.Tick());
    }

    [Fact]
    public void Back_within_the_grace_resumes()
    {
        var a = New(); a.Attached();
        Assert.Equal(AttendanceAction.Hold, a.Detached());
        Wait(29.9);
        Assert.Equal(AttendanceAction.None, a.Tick());
        Assert.Equal(AttendanceAction.Resume, a.Attached());
    }

    [Fact]
    public void Back_after_the_grace_resumes_nothing_then_a_new_grace_starts()
    {
        var a = New(); a.Attached(); a.Detached();
        Wait(30);
        Assert.Equal(AttendanceAction.Abandon, a.Tick());
        Assert.Equal(AttendanceAction.None, a.Tick());
        Wait(60);
        Assert.Equal(AttendanceAction.Return, a.Attached());
        Assert.Equal(AttendanceAction.Hold, a.Detached());
        Wait(5);
        Assert.Equal(AttendanceAction.Resume, a.Attached());
    }

    [Fact]
    public void A_computer_that_slept_through_the_grace_resumes_nothing()
    {
        var a = New(); a.Attached(); a.Detached();
        Wait(300);   // no tick in between
        Assert.Equal(AttendanceAction.Return, a.Attached());
    }

    [Fact]
    public void Nobody_back_in_ten_minutes_ends_it()
    {
        var a = New(); a.Attached(); a.Detached();
        Wait(30);  Assert.Equal(AttendanceAction.Abandon, a.Tick());
        Wait(570); Assert.Equal(AttendanceAction.Expire, a.Tick());
    }

    // ── Markup ───────────────────────────────────────────────────────────────

    [Fact]
    public void Text_cannot_become_markup_and_is_ascii()
        => Assert.Equal("&lt;popStream/&gt; a&amp;b &quot;it&#8217;s&quot; &#128274;\r\n",
                        FrontendMarkup.Line("<popStream/> a&b \"it’s\" 🔒\u001b"));

    [Fact]
    public void Inline_links_become_command_links()
        => Assert.Equal("Go <d cmd=\"n\">north</d> or <d cmd=\"say &quot;hi&quot;\">talk</d>.\r\n",
                        FrontendMarkup.Line("Go {north:n} or {talk:say \"hi\"}."));

    [Fact]
    public void Window_ids_cannot_collide_with_the_games_streams()
        => Assert.Equal("genie-my-menu", FrontendMarkup.WindowId(" My Menu "));

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: x\r\n", false)]
    [InlineData("OPTIONS /x HTTP/1.1\r\n", false)]
    [InlineData("\u0016\u0003\u0001", false)]
    [InlineData("SET_FRONTEND_PID 12\r\n", true)]
    [InlineData("get my sword\r\n", true)]
    [InlineData("LOOK\r\n", true)]
    public void A_web_page_is_not_a_frontend(string first, bool frontend)
        => Assert.Equal(frontend, FrontendListener.LooksLikeFrontend(Encoding.Latin1.GetBytes(first)));
}
