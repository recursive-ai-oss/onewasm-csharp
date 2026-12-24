namespace RecursiveAI.OneWasm.Binary;

/// <summary>What an atomic instruction does.</summary>
internal enum AtomicKind
{
    Load,
    Store,
    Add,
    Subtract,
    And,
    Or,
    Xor,
    Exchange,
    CompareExchange,
    Notify,
    Wait,
    Fence,
}

/// <summary>
/// The numbers after the 0xFE prefix (threads proposal, "Atomic Memory Accesses"): notify, two waits and the fence,
/// then from 0x10 nine kinds of access, each in the same seven shapes.
/// </summary>
internal static class AtomicCodes
{
    public const int Notify = 0x00;
    public const int Wait32 = 0x01;
    public const int Wait64 = 0x02;
    public const int Fence = 0x03;
    public const int FirstAccess = 0x10;
    public const int Last = 0x4E;

    private const int Shapes = 7;

    public static bool IsDefined(uint code) => code is <= Fence or >= FirstAccess and <= Last;

    public static AtomicKind Kind(int code) => code switch
    {
        Notify => AtomicKind.Notify,
        Wait32 or Wait64 => AtomicKind.Wait,
        Fence => AtomicKind.Fence,
        _ => (AtomicKind)((code - FirstAccess) / Shapes),
    };

    /// <summary>The bytes accessed; 0 for the fence.</summary>
    public static int Width(int code) => code switch
    {
        Notify or Wait32 => 4,
        Wait64 => 8,
        Fence => 0,
        _ => ((code - FirstAccess) % Shapes) switch { 0 => 4, 1 => 8, 2 or 4 => 1, 3 or 5 => 2, _ => 4 },
    };

    /// <summary>Whether an access's values are <c>i64</c> rather than <c>i32</c>.</summary>
    public static bool Is64(int code) => (code - FirstAccess) % Shapes is 1 or >= 4;
}
