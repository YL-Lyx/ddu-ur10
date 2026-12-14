using DDU.UR10.Core.Rtde;

namespace DDU.UR10.Core.Robot;

/// <summary>
/// The RTDE registers our program uses. The PC writes <see cref="DoubleCount"/> input double registers (joint
/// velocities) and <see cref="IntCount"/> input int registers (counter, session, re-arm token, command); the program
/// writes <see cref="OutputIntCount"/> output int registers (heartbeat, session echo, state, halt reason) at the same
/// indices as the input ints. Input registers are claimed per RTDE client and the controller answers IN_USE for
/// taken ones; output registers cannot be claimed (anyone may write them), so we use the indices of our free input int
/// block, where another client's outputs are least likely.
/// </summary>
public sealed record RegisterBlock(int DoubleBase, int IntBase)
{
    public const int DoubleCount = 6;
    public const int IntCount = 4;
    public const int OutputIntCount = 4;

    /// <summary>Input int offsets.</summary>
    public const int Counter = 0, Session = 1, RearmToken = 2, Command = 3;

    /// <summary>Output int offsets.</summary>
    public const int Heartbeat = 0, SessionEcho = 1, State = 2, HaltReason = 3;

    public int OutputIntBase => IntBase;

    /// <summary>Input recipe in the order <see cref="UrController"/> writes it: 6 doubles, then 4 ints.</summary>
    public IReadOnlyList<string> InputNames =>
        Enumerable.Range(DoubleBase, DoubleCount).Select(i => $"input_double_register_{i}")
            .Concat(Enumerable.Range(IntBase, IntCount).Select(i => $"input_int_register_{i}"))
            .ToArray();

    /// <summary>Output recipe of the control link: heartbeat, session echo, state, halt reason.</summary>
    public IReadOnlyList<string> OutputNames =>
        Enumerable.Range(OutputIntBase, OutputIntCount).Select(i => $"output_int_register_{i}").ToArray();

    public override string ToString() =>
        $"input doubles {DoubleBase}-{DoubleBase + DoubleCount - 1}, input ints {IntBase}-{IntBase + IntCount - 1}, " +
        $"output ints {OutputIntBase}-{OutputIntBase + OutputIntCount - 1}";
}

/// <summary>Which of the RTDE-client registers (24..47) the controller reported as taken or unknown.</summary>
public sealed record RegisterSurvey(
    IReadOnlyList<int> TakenDoubles,
    IReadOnlyList<int> TakenInts,
    IReadOnlyList<int> MissingDoubles,
    IReadOnlyList<int> MissingInts,
    RegisterBlock? Block)
{
    /// <summary>Typical holders, from the UR forum's register overview (approximate, +-1 register).</summary>
    public const string KnownHolders =
        "OnRobot (doubles 24-35, ints 24-27), Remote TCP (doubles 24-31, ints 24-26), ActiNav (doubles 36-47, " +
        "ints 44-46), Robotiq (doubles 40-45, ints 40-42), ur_rtde with upper-range registers, an enabled fieldbus " +
        "(EtherNet/IP or PROFINET under Installation > Fieldbus), or another PC";

    public string Describe()
    {
        var parts = new List<string>();
        if (Block is not null) parts.Add($"free block: {Block}");
        else parts.Add("no free block of 6 input doubles and 4 input ints in registers 24-47");
        if (TakenDoubles.Count > 0 || TakenInts.Count > 0)
            parts.Add($"in use by another client: doubles {RegisterSearch.Ranges(TakenDoubles)}, ints {RegisterSearch.Ranges(TakenInts)}");
        if (MissingDoubles.Count > 0 || MissingInts.Count > 0)
            parts.Add($"unknown to this controller (PolyScope older than 3.9?): doubles {RegisterSearch.Ranges(MissingDoubles)}, " +
                      $"ints {RegisterSearch.Ranges(MissingInts)}");
        if (Block is null && (TakenDoubles.Count > 0 || TakenInts.Count > 0))
            parts.Add($"typical holders: {KnownHolders}");
        return string.Join("; ", parts);
    }
}

/// <summary>Finds a free register block from 24 upward.</summary>
public static class RegisterSearch
{
    public const int First = 24, Last = 47;

    /// <summary>Lowest free double block and lowest free int block at or above <paramref name="first"/>, each
    /// searched on its own; null if either does not fit below register 47.</summary>
    public static RegisterBlock? Find(IReadOnlyCollection<int> unusableDoubles, IReadOnlyCollection<int> unusableInts,
        int first = First)
    {
        int d = FirstRun(unusableDoubles, RegisterBlock.DoubleCount, first);
        int i = FirstRun(unusableInts, RegisterBlock.IntCount, first);
        return d < 0 || i < 0 ? null : new RegisterBlock(d, i);
    }

    static int FirstRun(IReadOnlyCollection<int> unusable, int length, int first)
    {
        for (int start = Math.Max(first, First); start + length - 1 <= Last; start++)
        {
            bool free = true;
            for (int k = start; k < start + length && free; k++) free = !unusable.Contains(k);
            if (free) return start;
        }
        return -1;
    }

    /// <summary>
    /// Asks the controller which input registers 24..47 another client holds: one input SETUP for the doubles and one
    /// for the ints on a fresh connection, which is closed right after. Never sends START and never writes a register,
    /// so it changes nothing on the robot. Throws <see cref="IOException"/> (incl. ConnectFailureException) on
    /// network errors.
    /// </summary>
    public static RegisterSurvey Survey(string host, int port = RtdeProtocol.Port, int first = First,
        CancellationToken cancel = default)
    {
        using var c = RtdeConnection.Open(host, port, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2), cancel);
        var doubles = c.TrySetupInputs(Names("input_double_register_", first));
        var ints = c.TrySetupInputs(Names("input_int_register_", first));
        return FromSetups(doubles, ints, first);
    }

    /// <summary>Builds the survey from the two setup replies (registers <paramref name="first"/>..47).</summary>
    public static RegisterSurvey FromSetups(RtdeInputSetup doubles, RtdeInputSetup ints, int first = First)
    {
        static List<int> Where(RtdeInputSetup s, int first, Func<string, bool> test) =>
            Enumerable.Range(0, s.Types.Count).Where(k => test(s.Types[k])).Select(k => first + k).ToList();
        static bool Missing(string t) => t != "IN_USE" && RtdeProtocol.SizeOf(t) < 0;

        var takenD = Where(doubles, first, t => t == "IN_USE");
        var takenI = Where(ints, first, t => t == "IN_USE");
        var missingD = Where(doubles, first, Missing);
        var missingI = Where(ints, first, Missing);
        var block = Find(takenD.Concat(missingD).ToArray(), takenI.Concat(missingI).ToArray(), first);
        return new RegisterSurvey(takenD, takenI, missingD, missingI, block);
    }

    static string[] Names(string prefix, int first) =>
        Enumerable.Range(first, Last - first + 1).Select(i => prefix + i).ToArray();

    /// <summary>"24-27, 30" style list; "none" when empty.</summary>
    public static string Ranges(IReadOnlyList<int> values)
    {
        if (values.Count == 0) return "none";
        var sorted = values.Distinct().OrderBy(v => v).ToList();
        var parts = new List<string>();
        int start = sorted[0], prev = sorted[0];
        foreach (int v in sorted.Skip(1).Append(int.MinValue))
        {
            if (v == prev + 1) { prev = v; continue; }
            parts.Add(start == prev ? $"{start}" : $"{start}-{prev}");
            start = prev = v;
        }
        return string.Join(", ", parts);
    }
}
