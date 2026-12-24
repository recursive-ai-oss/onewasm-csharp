namespace RecursiveAI.OneWasm.Binary;

/// <summary>A part of the module's bytes.</summary>
internal readonly record struct ByteRange(int Offset, int Length);
