using RecursiveAI.OneWasm.Validation;
using static RecursiveAI.OneWasm.Tests.Validation.Wasm;

namespace RecursiveAI.OneWasm.Tests.Validation;

public class SinkTests
{
    [Fact]
    public void ReportsFrameSlotsAndSkipsUnreachableCode()
    {
        // (param i32) (local i64) block (result i32): local.get 0, i32.const 7, br_if 0, br 0, i32.const 1, block end; end
        byte[] bytes = WithBody(
            [I32], [I32], [1, 1, I64, 0x02, I32, 0x20, 0, 0x41, 7, 0x0D, 0, 0x0C, 0, 0x41, 1, 0x02, 0x40, 0x0B, 0x0B, 0x0B]);
        var sink = new Recorder([]);
        BodyDecoder.Decode(WasmModule.Compile(bytes).Data, 0, ref sink);

        Assert.Equal(
            [
                "begin locals=2 base=2",
                "Block base=2",
                "LocalGet top=2 value=0",
                "I32Const top=3 value=7",
                "br_if cond=3 0:2->2",
                "br 1:2->2",
                "end 1 False",
                "end 0 True",
                "slots=4",
            ],
            sink.Events);
    }

    private readonly struct Recorder(List<string> events) : IBodySink
    {
        public List<string> Events => events;

        public void BeginBody(in BodyInfo body) => events.Add($"begin locals={body.Locals.Length} base={body.OperandBase}");

        public void Instruction(in InstructionInfo instruction) =>
            events.Add($"{instruction.Opcode} top={instruction.Top} value={instruction.Value}");

        public void Block(in BlockInfo block) => events.Add($"Block base={block.BaseSlot}");

        public void Loop(in BlockInfo block) => events.Add("Loop");

        public void If(in BlockInfo block) => events.Add("If");

        public void Else(in BlockInfo block) => events.Add("Else");

        public void End(in BlockInfo block) => events.Add($"end {block.Depth} {block.FallsThrough}");

        public void Branch(in BranchInfo branch) =>
            events.Add($"br {branch.Depth}:{branch.SourceSlot}->{branch.TargetSlot}");

        public void BranchIf(int conditionSlot, in BranchInfo branch) =>
            events.Add($"br_if cond={conditionSlot} {branch.Values.Length - 1}:{branch.SourceSlot}->{branch.TargetSlot}");

        public void BranchTable(int selectorSlot, int targetCount) => events.Add("br_table");

        public void BranchTableTarget(int index, in BranchInfo branch) => events.Add("target");

        public void EndBody(int frameSlots) => events.Add($"slots={frameSlots}");

        public void Try(in BlockInfo block) => events.Add("Try");

        public void CatchClause(in CatchInfo clause) => events.Add($"clause {clause.TagIndex}");

        public void TryTable(in BlockInfo block) => events.Add("TryTable");

        public void Catch(in BlockInfo block, int tagIndex, ReadOnlySpan<WasmValueType> values) => events.Add($"catch {tagIndex}");

        public void Delegate(in BlockInfo block, int targetDepth) => events.Add($"delegate {targetDepth}");
    }
}
