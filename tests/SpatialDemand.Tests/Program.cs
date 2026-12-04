using System;
using System.Collections.Generic;

// Portable checks for the model code. They do not test the game: there is no ECS,
// serialization, pathfinding or in-game effect here.
internal static class Program
{
    private static int passed, failed;

    private static int Main()
    {
        CapabilityTests.Run(Test);
        NearbyTests.Run(Test);
        ModelTests.Run(Test);
        FollowUpTests.Run(Test);
        StaffingTests.Run(Test);
        LedgerTests.Run(Test);
        ExitAndJobTests.Run(Test);
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static void Test(string name, Action check)
    {
        try { check(); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
}

internal static class Assert
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }
    public static void True(bool condition, string message = "condition was false")
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
