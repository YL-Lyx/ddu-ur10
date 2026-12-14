using System.Globalization;
using System.Text.RegularExpressions;
using DDU.UR10.Core.Robot;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class UrControllerTests
{
    static bool WaitUntil(Func<bool> condition, double seconds = 5)
    {
        var end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (MonoClock.Now < end)
        {
            if (condition()) return true;
            Thread.Sleep(5);
        }
        return condition();
    }

    /// <summary>Connected controller with a fresh state; the caller disposes both.</summary>
    static UrController Connected(FakeUrController fake, UrControllerOptions? options = null)
    {
        var c = new UrController("127.0.0.1", fake.Options(options));
        c.Connect();
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.ReadOnly && c.Reader.Latest is not null),
            $"read-only state (status {c.Status}, {c.StatusText})");
        return c;
    }

    static UrController Started(FakeUrController fake, UrControllerOptions? options = null)
    {
        var c = Connected(fake, options);
        Assert.True(c.TryStartProgram(false, out string reason), $"start: {reason}");
        return c;
    }

    static void RearmAndWaitRunning(UrController c, FakeUrController fake)
    {
        c.Rearm();
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.Running && fake.ProgramRunning),
            $"running (status {c.Status}, {c.StatusText}, fake running {fake.ProgramRunning})");
    }

    // ------------------------------------------------------------------------------------------------ registers

    [Test]
    public static void RegisterSearchSkipsTakenRegisters()
    {
        var onRobot = RegisterSearch.Find(Enumerable.Range(24, 12).ToArray(), Enumerable.Range(24, 4).ToArray());
        Assert.Equal(new RegisterBlock(36, 28), onRobot, "block after OnRobot's 24-35 / 24-27");

        var gaps = RegisterSearch.Find([24, 30], [25, 31]);
        Assert.Equal(new RegisterBlock(31, 26), gaps, "first runs that fit between taken registers");

        var none = RegisterSearch.Find([24, 30, 36, 42], []);   // no six free doubles in a row
        Assert.Equal(null, none, "no block");
        Assert.Equal("24-27, 30, 32-33", RegisterSearch.Ranges([33, 24, 25, 26, 27, 30, 32]), "ranges");
    }

    [Test]
    public static void SurveyReportsInUseRegistersAndNeverStarts()
    {
        using var fake = new FakeUrController();
        foreach (int i in Enumerable.Range(24, 12)) fake.ForeignClaims.Add($"input_double_register_{i}");
        foreach (int i in Enumerable.Range(24, 4)) fake.ForeignClaims.Add($"input_int_register_{i}");

        var survey = RegisterSearch.Survey("127.0.0.1", fake.RtdePort);
        Assert.Equal("24-35", RegisterSearch.Ranges(survey.TakenDoubles), "taken doubles");
        Assert.Equal("24-27", RegisterSearch.Ranges(survey.TakenInts), "taken ints");
        Assert.Equal(new RegisterBlock(36, 28), survey.Block, "chosen block");
        Assert.True(survey.Describe().Contains("doubles 36-41"), survey.Describe());
        Assert.Equal(0, fake.StartsWithInputs, "no START on a connection with inputs");
        Assert.True(WaitUntil(() => fake.ClaimCount == 0), "claims released when the probe closes");

        // all taken: no block, and the text names typical holders
        foreach (int i in Enumerable.Range(24, 24)) fake.ForeignClaims.Add($"input_int_register_{i}");
        var full = RegisterSearch.Survey("127.0.0.1", fake.RtdePort);
        Assert.Equal(null, full.Block, "no block");
        Assert.True(full.Describe().Contains("OnRobot"), full.Describe());
    }

    [Test]
    public static void InputSetupReportsInUseAndNotFoundByName()
    {
        using var fake = new FakeUrController(maxProtocol: 1);
        fake.ForeignClaims.Add("input_int_register_25");
        using var c = RtdeConnection.Open("127.0.0.1", fake.RtdePort);
        Assert.Equal(1, c.ProtocolVersion, "protocol v1");
        var e = Assert.Throws<RtdeRecipeException>(() =>
            c.SetupInputs(["input_double_register_24", "input_int_register_25", "input_int_register_99"]));
        Assert.Equal("input_int_register_25", e.InUse.Single(), "in use");
        Assert.Equal("input_int_register_99", e.NotFound.Single(), "not found");

        var recipe = c.SetupInputs(["input_double_register_24", "input_int_register_24"]);
        Assert.True(recipe.Id > 0, "recipe id in v1 too");
        c.SendInputs(recipe, [0.25, -7]);
        Assert.True(WaitUntil(() => fake.InDouble(24) == 0.25 && fake.InInt(24) == -7), "values written");
        Assert.Throws<ArgumentOutOfRangeException>(() => c.SendInputs(recipe, [0.0, 1.5]), "non-integral int");
    }

    // ------------------------------------------------------------------------------------------------ script

    [Test]
    public static void ScriptHasTheBlockAndInvariantNumbers()
    {
        var saved = CultureInfo.CurrentCulture;
        string script;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var options = new UrControllerOptions { MaxSpeedNorm = 1.25, HaltAfter = 0.08 };
            script = UrTeleopScript.Generate(new RegisterBlock(36, 28), 123456789, options);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }

        foreach (string expected in new[]
        {
            "def ddu_teleop():",
            "session_id = 123456789",
            "acc = 5.0", "decel = 4.0", "vmax = 1.25", "halt_after = 0.08", "exit_after = 1.0",
            "qd = [read_input_float_register(36), read_input_float_register(37), read_input_float_register(38), " +
                "read_input_float_register(39), read_input_float_register(40), read_input_float_register(41)]",
            "counter = read_input_integer_register(28)",
            "read_input_integer_register(29) != session_id",
            "rearm_token = read_input_integer_register(30)",
            "cmd = read_input_integer_register(31)",
            "write_output_integer_register(28, heartbeat)",
            "write_output_integer_register(29, session_id)",
            "write_output_integer_register(30, 1)",
            "write_output_integer_register(31, why)",
            "rtde_set_watchdog(\"input_int_register_28\", 1.0, \"stop\")",
            "set_tcp(p[0.0, 0.0, 0.0, 0.0, 0.0, 0.0])",
            "steptime = get_steptime()",
            "speedj(qd, acc, steptime)",
            "stopj(decel)",
            "sync()",
        })
        {
            Assert.True(script.Contains(expected), $"script contains: {expected}");
        }
        Assert.False(Regex.IsMatch(script, @"\d,\d"), "no decimal commas");
        Assert.False(script.Contains('\r'), "LF line ends");
        Assert.True(script.All(ch => ch < 128), "ASCII");
        Assert.False(script.Contains("register(24"), "no default indices left");
        Assert.True(FakeProgram.Parse(script) is { D: 36, I: 28, O: 28, Session: 123456789 }, "the fake reads the same layout");

        // balanced blocks: every def / if / while has an end (elif and else do not open one)
        int opens = Regex.Matches(script, @"^\s*(def|if|while)\b", RegexOptions.Multiline).Count;
        int ends = Regex.Matches(script, @"^\s*end\s*$", RegexOptions.Multiline).Count;
        Assert.Equal(opens, ends, "def/if/while vs end");
    }

    // ------------------------------------------------------------------------------------------------ start

    [Test]
    public static void StartSequenceZeroesUploadsAndWaitsHalted()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake);

        Assert.Equal(UrControlStatus.Halted, c.Status, "status");
        Assert.True(c.ProgramIsOurs, "ours");
        Assert.True(c.ProgramHalted, "halted");
        Assert.Equal(UrHaltReason.Start, c.HaltReason, "halt reason");
        Assert.Equal(new RegisterBlock(24, 24), c.Block, "block");
        Assert.Equal(1, fake.ScriptCount, "one script");
        Assert.Equal(c.LastScript, fake.Scripts[0], "uploaded text");
        Assert.True(fake.Scripts[0].Contains($"session_id = {c.SessionId}"), "script carries our session");
        Assert.Equal(c.SessionId, fake.OutInt(25), "session echo");
        Assert.True(c.HeartbeatAgeSeconds < 0.5, $"fresh heartbeat {c.HeartbeatAgeSeconds}");

        // the control link zeroed everything first, then wrote our session with counter 1, 2, ...
        var packages = fake.PackagesFrom(fake.LastInputConnection);
        Assert.True(packages[0].Values.All(v => v == 0), "first package is all zeros");
        Assert.Equal(c.SessionId, (int)packages[1].Values[7], "session from the second package on");
        Assert.Equal(1.0, packages[1].Values[6], "counter starts at 1");
        Assert.Equal(1, fake.StartsWithInputs, "START only on the control link");
    }

    [Test]
    public static void OneInputPackagePerReceivedPacketWithIncrementingCounter()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake);
        long received = 0;
        c.Reader.StateReceived += _ => Interlocked.Increment(ref received);

        long r0 = Interlocked.Read(ref received), s0 = c.PackagesSent;
        Thread.Sleep(600);
        long r1 = Interlocked.Read(ref received), s1 = c.PackagesSent;
        Assert.True(r1 - r0 > 20, $"packets arrived ({r1 - r0})");
        Assert.True(Math.Abs((s1 - s0) - (r1 - r0)) <= 1, $"sent {s1 - s0} for {r1 - r0} received");

        var counters = fake.PackagesFrom(fake.LastInputConnection).Skip(1).Select(p => (int)p.Values[6]).ToList();
        for (int i = 1; i < counters.Count; i++)
            Assert.Equal(counters[i - 1] + 1, counters[i], $"counter step at {i}");
        Assert.True(WaitUntil(() => Math.Abs(fake.PackagesFrom(fake.LastInputConnection).Count - 1 - c.PackagesSent) <= 1),
            "every package reached the controller");
    }

    [Test]
    public static void RefusesWhenNotRunningNormalOrAnotherProgramRuns()
    {
        using var fake = new FakeUrController();
        using var c = Connected(fake);

        fake.RobotMode = 5;
        Assert.True(WaitUntil(() => c.Reader.Latest?.RobotMode == 5), "idle seen");
        Assert.False(c.TryStartProgram(true, out string reason), "refused when IDLE");
        Assert.True(reason.Contains("IDLE"), reason);

        fake.RobotMode = RobotModes.Running;
        fake.SafetyMode = 3;
        Assert.True(WaitUntil(() => c.Reader.Latest is { RobotMode: 7, SafetyMode: 3 }), "protective stop seen");
        Assert.False(c.TryStartProgram(true, out reason), "refused in a protective stop");
        Assert.True(reason.Contains("PROTECTIVE_STOP"), reason);

        fake.SafetyMode = RobotModes.Normal;
        fake.OtherProgramRunning = true;
        Assert.True(WaitUntil(() => c.Reader.Latest is { SafetyMode: 1, RuntimeState: 2 }), "other program seen");
        Assert.False(c.TryStartProgram(false, out reason), "refused while another program plays");
        Assert.True(reason.Contains("PLAYING") && reason.Contains("replaceRunningProgram"), reason);
        Assert.Equal(0, fake.ScriptCount, "nothing sent");
        Assert.Equal(0, fake.InputSetups, "no registers touched");
        Assert.Equal(UrControlStatus.ReadOnly, c.Status, "still read-only");

        Assert.True(c.TryStartProgram(true, out reason), $"replacing is allowed when asked: {reason}");
        Assert.Equal(UrControlStatus.Halted, c.Status, "ours now");
    }

    [Test]
    public static void StartFailsCleanlyWhenTheProgramNeverAnswers()
    {
        using var fake = new FakeUrController { RunScripts = false };
        using var c = Connected(fake, new UrControllerOptions { StartTimeout = TimeSpan.FromSeconds(0.6) });
        Assert.False(c.TryStartProgram(false, out string reason), "no heartbeat, no start");
        Assert.True(reason.Contains("did not report back"), reason);
        Assert.Equal(UrControlStatus.Faulted, c.Status, "faulted after sending");
        Assert.False(c.ProgramIsOurs, "not ours");
        Assert.True(WaitUntil(() => fake.ClaimCount == 0), "link closed");
        for (int i = 0; i < 6; i++) Assert.Equal(0.0, fake.InDouble(24 + i), $"double {24 + i} zeroed");
        for (int i = 0; i < 4; i++) Assert.Equal(0, fake.InInt(24 + i), $"int {24 + i} zeroed");
    }

    // ------------------------------------------------------------------------------------------------ commands

    [Test]
    public static void HaltAndRearm()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake);
        c.CommandSource = (_, qd) => { qd[0] = 0.1; return true; };

        Thread.Sleep(150);
        Assert.Equal(0.0, fake.InDouble(24), "zeros while halted, whatever the source says");
        Assert.True(fake.ProgramAlive && !fake.ProgramRunning, "program halted");

        RearmAndWaitRunning(c, fake);
        Assert.True(WaitUntil(() => fake.InDouble(24) == 0.1), "velocity written while running");
        Assert.False(c.ProgramHalted, "not halted");

        c.Halt();
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.Halted && fake.ProgramReason == UrHaltReason.HoldCommand),
            $"halted on hold ({c.Status}, {fake.ProgramReason})");
        Assert.True(WaitUntil(() => fake.InDouble(24) == 0), "zeros after hold");
        Assert.Equal(UrHaltReason.HoldCommand, c.HaltReason, "reported reason");
        Assert.True(c.StatusText.Contains("hold"), c.StatusText);

        RearmAndWaitRunning(c, fake);
        Assert.True(WaitUntil(() => fake.InDouble(24) == 0.1), "moving again after re-arm");
    }

    [Test]
    public static void StallHaltsAndStaysHaltedUntilRearm()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake);
        c.CommandSource = (_, qd) => { qd[1] = -0.2; return true; };
        RearmAndWaitRunning(c, fake);

        fake.FreezeInputs = true;   // the program sees no new counter
        Assert.True(WaitUntil(() => fake.ProgramReason == UrHaltReason.NoNewCommand, 2), "program halted after 0.1 s");
        Thread.Sleep(100);
        fake.FreezeInputs = false;  // commands flow again ...

        Thread.Sleep(300);          // ... but the program stays halted
        Assert.True(fake.ProgramAlive && !fake.ProgramRunning, "still halted");
        Assert.Equal(UrControlStatus.Halted, c.Status, "status halted");
        Assert.Equal(UrHaltReason.NoNewCommand, c.HaltReason, "reason");
        Assert.True(c.StatusText.Contains("no new command"), c.StatusText);
        Assert.Equal(0.0, fake.InDouble(25), "zeros while halted");

        RearmAndWaitRunning(c, fake);
        Assert.True(WaitUntil(() => fake.InDouble(25) == -0.2), "moving after re-arm");
    }

    [Test]
    public static void ProgramExitsAfterLongStallAndIsReportedNotRestarted()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake, new UrControllerOptions { ExitAfter = 0.4 });
        fake.FreezeInputs = true;
        Assert.True(WaitUntil(() => !fake.ProgramAlive, 3), "program exited");
        Assert.Equal("no new counter", fake.ExitReason, "exit reason");
        fake.FreezeInputs = false;
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.Faulted), $"faulted ({c.Status})");
        Assert.True(c.StatusText.Contains("ended"), c.StatusText);
        Thread.Sleep(300);
        Assert.Equal(1, fake.ScriptCount, "never restarted");
        Assert.True(WaitUntil(() => fake.ClaimCount == 0), "link closed");
    }

    [Test]
    public static void CommandSourceExceptionsAndBadValuesBecomeZeros()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake);
        c.CommandSource = (_, qd) => { qd[0] = 0.3; return true; };
        RearmAndWaitRunning(c, fake);
        Assert.True(WaitUntil(() => fake.InDouble(24) == 0.3), "moving");

        c.CommandSource = (_, qd) => { qd[0] = 0.3; throw new InvalidOperationException("teleop bug"); };
        Assert.True(WaitUntil(() => fake.InDouble(24) == 0), "zeros after an exception");
        Assert.True(c.CommandFault?.Contains("teleop bug") == true, $"fault text: {c.CommandFault}");
        Assert.Equal(UrControlStatus.Running, c.Status, "an exception alone does not halt");
        Assert.True(c.StatusText.Contains("teleop bug"), c.StatusText);

        c.CommandSource = (_, qd) => { qd[0] = 0.2; return false; };
        Thread.Sleep(100);
        Assert.Equal(0.0, fake.InDouble(24), "false means zeros");

        c.CommandSource = (_, qd) => { qd[2] = double.NaN; return true; };
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.Halted), "NaN holds the program");
        Assert.True(c.CommandFault?.Contains("non-finite") == true, $"{c.CommandFault}");
        Assert.Equal(0.0, fake.InDouble(26), "NaN never written");

        c.CommandSource = (_, qd) => { qd[0] = 2.0; return true; };
        c.Rearm();   // runs for a packet or two, then the PC sees the cap and holds
        Assert.True(WaitUntil(() => c.CommandFault?.Contains("cap") == true && c.Status == UrControlStatus.Halted),
            $"over the cap holds the program ({c.Status}, {c.CommandFault})");
        Assert.True(fake.PackagesFrom(fake.LastInputConnection).All(p => Math.Abs(p.Values[0]) <= 1.5), "never over the cap");
    }

    [Test]
    public static void StopProgramZeroesRegistersAndClosesTheLink()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake);
        c.CommandSource = (_, qd) => { qd[3] = 0.2; return true; };
        RearmAndWaitRunning(c, fake);
        Assert.True(WaitUntil(() => fake.InDouble(27) == 0.2), "moving");

        c.StopProgram();
        Assert.Equal(UrControlStatus.Exited, c.Status, "exited");
        Assert.Equal("Program stopped.", c.StatusText, "text");
        Assert.Equal("exit command", fake.ExitReason, "the program took the exit command");
        Assert.False(c.ProgramIsOurs, "not ours");
        Assert.True(WaitUntil(() => fake.ClaimCount == 0), "registers released");
        for (int i = 0; i < 6; i++) Assert.Equal(0.0, fake.InDouble(24 + i), $"input double {24 + i}");
        for (int i = 0; i < 4; i++) Assert.Equal(0, fake.InInt(24 + i), $"input int {24 + i}");
        for (int i = 0; i < 4; i++) Assert.Equal(0, fake.OutInt(24 + i), $"output int {24 + i}");
        Assert.True(c.Reader.Status == RtdeReaderStatus.Streaming, "the reader keeps running");

        // a second start works and gets a new session
        int first = c.SessionId;
        Assert.True(c.TryStartProgram(false, out string reason), $"restart by the user: {reason}");
        Assert.True(c.SessionId != first, "new session");
    }

    [Test]
    public static void ReplacedProgramIsDetected()
    {
        using var fake = new FakeUrController();
        using var c = Started(fake, new UrControllerOptions { HeartbeatTimeout = 0.4 });
        RearmAndWaitRunning(c, fake);

        fake.ReplaceProgram();   // heartbeat stops, session echo stays, runtime_state stays PLAYING
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.Faulted, 3), $"faulted ({c.Status})");
        Assert.True(c.StatusText.Contains("stopped reporting"), c.StatusText);
        Assert.False(c.ProgramIsOurs, "not ours");
        Assert.True(WaitUntil(() => fake.ClaimCount == 0), "link closed");
        Thread.Sleep(300);
        Assert.Equal(1, fake.ScriptCount, "never restarted");

        // Someone else's program writes the session register: detected at once, before the heartbeat timeout.
        fake.OtherProgramRunning = false;
        Assert.True(WaitUntil(() => c.Reader.Latest?.RuntimeState == 1), "other program gone");
        Assert.True(c.TryStartProgram(false, out string reason), $"started again by the user: {reason}");
        fake.ReplaceProgram();
        fake.WriteOutputInt(25, 4242);
        Assert.True(WaitUntil(() => c.Status == UrControlStatus.Faulted, 1), $"faulted at once ({c.Status})");
        Assert.True(c.StatusText.Contains("4242"), c.StatusText);
    }

    [Test]
    public static void FlangePosesAreMarkedOnlyWhileOurProgramRuns()
    {
        using var fake = new FakeUrController();
        using var c = Connected(fake);
        Assert.True(c.Reader.History.TryGetFlangePose(c.Reader.History.Range.Last, out _, out bool calibrated), "pose");
        Assert.False(calibrated, "nominal FK while read-only");
        Assert.False(c.TcpIsFlange, "TCP is not the flange");

        Assert.True(c.TryStartProgram(false, out string reason), reason);
        Assert.True(WaitUntil(() => c.TcpIsFlange), "flange once our program runs");
        Assert.True(WaitUntil(() => c.Reader.History.TryGetFlangePose(c.Reader.History.Range.Last, out _, out bool cal) && cal),
            "calibrated flange in the history");
        c.StopProgram();
        Assert.False(c.TcpIsFlange, "not after the stop");
    }

    // ------------------------------------------------------------------------------------------------ preflight, dashboard

    [Test]
    public static void PreflightPassesOnAHealthyUr10()
    {
        using var fake = new FakeUrController { SpeedFraction = 0.3 };
        using var c = new UrController("127.0.0.1", fake.Options());
        var p = c.RunPreflightAsync().GetAwaiter().GetResult();
        Assert.False(p.HasErrors, p.Summary);
        Assert.Equal("UR10", p.Model, "model");
        Assert.Equal(new RegisterBlock(24, 24), p.Block, "block");
        Assert.True(p.Checks.Single(x => x.Name == "Speed slider").Level == UrCheckLevel.Warning, "slider warning");
        Assert.True(p.PolyscopeVersion?.Contains("3.15.8") == true, $"{p.PolyscopeVersion}");
        Assert.Equal(p, c.Preflight, "kept");
        Assert.True(fake.DashboardCommands.Count >= 5, "dashboard asked");
        Assert.True(fake.DashboardCommands.All(DashboardClient.ReadOnlyCommands.Contains),
            "only read-only dashboard commands: " + string.Join(", ", fake.DashboardCommands));
        Assert.Equal(0, fake.StartsWithInputs, "no START with inputs");
        Assert.Equal(0, fake.ScriptCount, "no program");
    }

    [Test]
    public static void PreflightRefusesOtherModelsAndOldSoftware()
    {
        using (var fake = new FakeUrController { Model = "UR5" })
        using (var c = new UrController("127.0.0.1", fake.Options()))
        {
            var p = c.RunPreflightAsync().GetAwaiter().GetResult();
            Assert.True(p.Refusal?.Contains("UR5") == true, p.Summary);
            Assert.False(c.TryStartProgram(false, out string reason), "refused");
            Assert.True(reason.Contains("UR5"), reason);
            Assert.Equal(0, fake.ScriptCount, "nothing sent");
        }
        using (var fake = new FakeUrController { Minor = 8 })
        using (var c = new UrController("127.0.0.1", fake.Options()))
        {
            var p = c.RunPreflightAsync().GetAwaiter().GetResult();
            Assert.True(p.Checks.Any(x => x.Name == "Software" && x.Level == UrCheckLevel.Error && x.Text.Contains("3.9")), p.Summary);
            Assert.False(c.TryStartProgram(false, out string reason), "refused");
            Assert.True(reason.Contains("3.9"), reason);
        }
    }

    [Test]
    public static void PreflightTreatsAMissingDashboardAsAWarning()
    {
        using var fake = new FakeUrController(dashboardEnabled: false);
        using var c = new UrController("127.0.0.1", fake.Options());
        var p = c.RunPreflightAsync().GetAwaiter().GetResult();
        Assert.False(p.HasErrors, p.Summary);
        Assert.True(p.Checks.Single(x => x.Name == "Dashboard").Level == UrCheckLevel.Warning, p.Summary);
        Assert.True(p.Checks.Single(x => x.Name == "Model").Level == UrCheckLevel.Warning, p.Summary);
    }

    [Test]
    public static void DashboardClientRefusesCommandsThatAreNotQueries()
    {
        using var fake = new FakeUrController();
        using (var d = DashboardClient.Connect("127.0.0.1", fake.DashboardPort))
        {
            Assert.True(d.Greeting.Contains("Dashboard"), d.Greeting);
            foreach (string cmd in new[] { "play", "stop", "pause", "power on", "brake release", "unlock protective stop", "load x.urp", "shutdown" })
                Assert.Throws<ArgumentException>(() => d.Query(cmd), cmd);
            Assert.Equal("RUNNING", d.RobotMode(), "robot mode");
            Assert.Equal("UR10", d.RobotModel(), "model");
        }
        Assert.True(WaitUntil(() => fake.DashboardCommands.Contains("quit")), "quit on dispose");
        Assert.Equal("robotmode, get robot model, quit", string.Join(", ", fake.DashboardCommands), "nothing else sent");
    }

    // ------------------------------------------------------------------------------------------------ dispose

    [Test]
    public static void DisposeNeverThrows()
    {
        new UrController("127.0.0.1").Dispose();   // never connected

        using (var fake = new FakeUrController())
        {
            var c = Connected(fake);
            c.Dispose();
            c.Dispose();   // twice
            Assert.False(c.TryStartProgram(true, out string reason), "no start after dispose");
            Assert.True(reason.Contains("disposed"), reason);
        }

        using (var fake = new FakeUrController())
        {
            var c = Started(fake);
            c.Rearm();
            c.Dispose();   // stops our program and zeroes
            Assert.Equal("exit command", fake.ExitReason, "program stopped by dispose");
            Assert.True(WaitUntil(() => fake.ClaimCount == 0), "link closed");
            Assert.Equal(RtdeReaderStatus.Stopped, c.Reader.Status, "reader stopped");
        }

        var orphan = default(UrController);
        using (var fake = new FakeUrController())
        {
            orphan = Started(fake);
        }   // the robot vanishes under a running program
        orphan.Dispose();
    }
}
