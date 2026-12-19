// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests.Resources;

public sealed class ScalarDataReadPolicyTests
{
    private static Gen5ShaderProgram BoundsProgram() => Program(
        ScalarLoad(0, 0, 16, 4), ScalarLoad(8, 0, 106, 2, immediateOffset: 16),
        Vop3(16, "VSubF32", 0, Gen5Operand.Scalar(106), Gen5Operand.Scalar(17)),
        Vop3(24, "VSubF32", 1, Gen5Operand.Scalar(107), Gen5Operand.Scalar(18)),
        Vop3(32, "VSubF32", 2, Gen5Operand.Scalar(19), Gen5Operand.Scalar(16)), EndProgram(40));

    private static ShaderResourcePlan Plan(Gen5ShaderProgram program, bool enabled, ShaderStage stage = ShaderStage.Compute) =>
        ShaderResourcePlan.Extract(program, stage, Hash, 0, 2, scalarDataOnDevice: enabled, bufferDescriptorsOnDevice: false);

    [Fact]
    public void SixBoundsWordsUseOneExactGpuRangeWithoutHostDataReads()
    {
        var program = BoundsProgram();
        var ordinary = Plan(program, false);
        Assert.Equal(6, ordinary.TableReads.Count);
        var plan = Plan(program, true);
        Assert.Empty(plan.TableReads);
        Assert.Empty(plan.FlattenedSlotByMemoryIndex);
        Assert.True(plan.Info.UsesDeviceAddresses);
        var range = Assert.Single(plan.DeviceAddressRanges);
        Assert.True(range.Bounded);
        Assert.True(range.Plannable);
        Assert.False(range.Written);
        Assert.Equal(0, range.FirstByte);
        Assert.Equal(24, range.EndByte);
        Assert.All(plan.Memory.Entries, memory => Assert.False(memory.PlanningOnly));

        static bool UnexpectedRead(ulong address, out uint value) => throw new InvalidOperationException($"Host read at {address:X}");
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], UnexpectedRead, UnexpectedRead),
            ref snapshot, ref specialization));
        var actual = Assert.Single(snapshot.DeviceAddressRanges);
        Assert.Equal(0x1000ul, actual.Base);
        Assert.Equal(24ul, actual.Size);
        Assert.True(actual.Planned);
        Assert.False(actual.Written);

        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 2),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void DescriptorWordsStillUseTheHostPlan()
    {
        var program = Program(ScalarLoad(0, 0, 4, 4), BufferLoad(8, 4), EndProgram(16));
        var plan = Plan(program, true);
        Assert.Equal(4, plan.TableReads.Count);
        Assert.Empty(plan.DeviceAddressRanges);
        Assert.False(plan.Info.UsesDeviceAddresses);
        Assert.Single(plan.Info.Buffers);
    }

    [Fact]
    public void DeviceBufferDescriptorsAreReadByTheShader()
    {        var program = Program(ScalarLoad(0, 0, 4, 4), BufferLoad(8, 4), EndProgram(16));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: true);
        Assert.Empty(plan.TableReads);
        Assert.Empty(plan.Info.Buffers);
        Assert.True(plan.Info.UsesDeviceAddresses);
        var memory = Assert.Single(plan.Memory.Entries, entry => entry.Kind == MemoryResourceKind.Buffer);
        Assert.True(memory.DeviceDescriptor);
        // The buffer the V# names is at an address no planned range covers: the whole mapping stays current.
        Assert.False(plan.DeviceAddressReadsBounded);
        Assert.False(plan.DeviceAddressReadsWindowed);

        static bool UnexpectedRead(ulong address, out uint value) => throw new InvalidOperationException($"Host read at {address:X}");
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], UnexpectedRead, UnexpectedRead),
            ref snapshot, ref specialization));

        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 2),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void ARawStoreThroughADeviceDescriptorStaysOnTheDevice()
    {
        var program = Program(ScalarLoad(0, 0, 4, 4), BufferStore(8, 4), EndProgram(16));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: true);
        var store = Assert.Single(plan.DeviceDescriptorAccesses);
        Assert.True(plan.Memory.Entries[store].DeviceDescriptor);
        Assert.Empty(plan.TableReads);
        Assert.Empty(plan.Info.Buffers);
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.True(plan.Info.WritesDeviceAddresses);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Compile(plan, program), out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void ARawAtomicThroughADeviceDescriptorStaysOnTheDevice()
    {
        var program = Program(ScalarLoad(0, 0, 4, 4), BufferAtomicAdd(8, 4), EndProgram(16));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: true);
        var atomic = Assert.Single(plan.DeviceDescriptorAccesses);
        Assert.True(plan.Memory.Entries[atomic].DeviceDescriptor);
        Assert.Empty(plan.Info.Buffers);
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.True(plan.Info.WritesDeviceAddresses);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(Compile(plan, program), out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    private static ShaderCompileRequest Compile(ShaderResourcePlan plan, Gen5ShaderProgram program)
    {
        static bool UnexpectedRead(ulong address, out uint value) => throw new InvalidOperationException($"Host read at {address:X}");
        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], UnexpectedRead, UnexpectedRead),
            ref snapshot, ref specialization));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 2),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        return new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
    }

    [Fact]
    public void ADeviceBufferDescriptorBehindTheShaderBaseDeclaresThePageTable()
    {
        // The V# is read relative to the program counter: the page table and its scratch must still be declared.
        var program = Program(
            new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Sop1, "SGetpcB64", [0u], [], [Gen5Operand.Scalar(4)], null),
            Sop2(4, "SAddU32", 4, Gen5Operand.Scalar(4), Operand(0x100)),
            Sop2(8, "SAddcU32", 5, Gen5Operand.Scalar(5), Operand(0)),
            ScalarLoad(12, 4, destination: 8, count: 4), BufferLoad(20, 8), EndProgram(28));
        var plan = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 64, bufferDescriptorsOnDevice: true);
        Assert.Single(plan.DeviceDescriptorAccesses);
        Assert.Empty(plan.Info.Buffers);
        Assert.True(plan.Info.UsesDeviceAddresses);
        var resources = ResourceMaterializer.ApplyTo(plan, new ResourceSpecialization());
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 64),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), BindingLayout.ReadsShaderBase(program), 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void AHostReadSpecializationProjectsOntoTheDeviceDescriptorPlan()
    {
        // A read through a loaded V# moves to the shader; the store keeps its host-bound buffer and its specialization.
        var program = Program(ScalarLoad(0, 0, 4, 4), ScalarLoad(8, 0, 8, 4, immediateOffset: 16),
            BufferLoad(16, 4), BufferStore(24, 8, formatted: true), EndProgram(32));
        var host = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: false);
        var device = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: true);
        Assert.Equal(2, host.Info.Buffers.Count);
        var kept = Assert.Single(device.Info.Buffers);
        Assert.Equal(24u, kept.FirstUsePc);

        var store = new BufferSpecialization(0x4D, DescriptorConstants.IdentityDestinationSelect);
        var recorded = new ResourceSpecialization
        {
            BaseBufferCount = 2,
            Buffers = [new(DescriptorConstants.InvalidFormat, DescriptorConstants.IdentityDestinationSelect), store],
        };
        var projected = DeviceBufferDescriptorPolicy.Project(host, device, recorded, out var reason);
        Assert.Empty(reason);
        Assert.NotNull(projected);
        Assert.Equal(1, projected.BaseBufferCount);
        Assert.Equal([store], projected.Buffers);
        ResourceMaterializer.ApplyTo(device, projected);

        // Candidate buffers follow the host plan's flattened table: they do not project.
        Assert.Null(DeviceBufferDescriptorPolicy.Project(host, device, new ResourceSpecialization
        {
            BaseBufferCount = 2,
            Buffers = [.. recorded.Buffers, store],
            BufferCandidateTables = [new(2, 1, 0, 1)],
        }, out reason));
        Assert.StartsWith("candidate_buffers=1", reason);
    }

    [Fact]
    public void ABufferPastTheHostBindingBudgetProjectsWithTheDefaultState()
    {
        // The host plan binds the reads up to its budget, which leaves the last store unbound; the device plan reads
        // every descriptor in the shader and stores through the page table, so it binds nothing.
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        for (var index = 0; index <= ShaderResourceInfo.MaxBuffers; index++)
        {
            instructions.Add(ScalarLoad(pc, 0, 4, 4, immediateOffset: 16 * index));
            instructions.Add(index == ShaderResourceInfo.MaxBuffers ? BufferStore(pc + 8, 4) : BufferLoad(pc + 8, 4));
            pc += 16;
        }
        instructions.Add(EndProgram(pc));
        var program = Program([.. instructions]);
        var host = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: false);
        var device = ShaderResourcePlan.Extract(program, ShaderStage.Compute, Hash, 0, 2, bufferDescriptorsOnDevice: true);
        Assert.DoesNotContain(host.Info.Buffers, buffer => buffer.Written);
        Assert.Empty(device.Info.Buffers);
        Assert.True(device.Info.WritesDeviceAddresses);

        var recorded = ResourceSpecialization.Default(host.Info);
        var projected = DeviceBufferDescriptorPolicy.Project(host, device, recorded, out var reason);
        Assert.Empty(reason);
        Assert.Equal(ResourceSpecialization.Default(device.Info), projected);
    }

    [Fact]
    public void BranchPredicatesStillUseTheHostPlan()
    {
        var program = Program(ScalarLoad(0, 0, 4), Sopc(8, "SCmpEqU32", Gen5Operand.Scalar(4), Operand(0)),
            Branch(12, "SCbranchScc1", 1), Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(4)), EndProgram(20));
        var plan = Plan(program, true);
        Assert.Single(plan.TableReads);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void DataBehindALoadedPointerIsReadOnTheDevice()
    {
        var program = Program(ScalarLoad(0, 0, 4, 2), ScalarLoad(8, 4, 16),
            Vop1(16, "VMovB32", 0, Gen5Operand.Scalar(16)), EndProgram(20));
        Assert.Equal(3, Plan(program, false).TableReads.Count);
        var plan = Plan(program, true);
        Assert.True(plan.Info.UsesDeviceAddresses);
        Assert.All(plan.TableReads, read => Assert.Equal(0u, plan.Memory[read.Value.MemoryIndex].Pc));

        // The host reads the pointer to plan the residency of the bytes it points at, never those bytes.
        static bool ReadPointer(ulong address, out uint value)
        {
            value = address switch
            {
                0x1000 => 0x2000,
                0x1004 => 0,
                _ => throw new InvalidOperationException($"Host read at {address:X}"),
            };
            return true;
        }

        var snapshot = new ResourceSnapshot();
        var specialization = new ResourceSpecialization();
        Assert.True(ResourceMaterializer.Materialize(plan, Inputs([0x1000, 0], ReadPointer, ReadPointer),
            ref snapshot, ref specialization));
        Assert.Contains(snapshot.DeviceAddressRanges, range => range is { Base: 0x2000, Size: 4, Planned: true, Written: false });

        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(resources.Info, BindingLayout.CollectUserDataRegisters(program, 0, 2),
            false, ShaderCompileRequest.RequiresFlattenedTable(plan, resources), false, 0);
        var request = new ShaderCompileRequest(plan, resources, layout) { WaveSize = 32 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    [Fact]
    public void GraphicsKeepsTheOrdinaryPolicy()
    {
        var plan = Plan(BoundsProgram(), true, ShaderStage.Pixel);
        Assert.Equal(6, plan.TableReads.Count);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void ASeparateScalarOffsetKeepsTheOrdinaryPolicy()
    {
        // The existing range planner bounds the instruction's immediate offset, not an extra SGPR offset.
        var program = Program(Sop1(0, "SMovB32", 4, Operand(16)),
            ScalarLoad(4, 0, 16, dynamicOffsetRegister: 4), Vop1(12, "VMovB32", 0, Gen5Operand.Scalar(16)), EndProgram(16));
        var plan = Plan(program, true);
        Assert.Single(plan.TableReads);
        Assert.Empty(plan.DeviceAddressRanges);
    }

    [Fact]
    public void ResidencyIncludesTheFirstDwordOfAnUnalignedScalarRead()
    {
        var plan = Plan(BoundsProgram(), true);
        var range = Assert.Single(DeviceAddressRangePlanner.EvaluateInterpreted(plan, Inputs([0x1003, 0])));
        Assert.Equal(0x1000ul, range.Base);
        Assert.Equal(27ul, range.Size);
        plan.CompileEvaluatorNow();
        Assert.Equal(range, Assert.Single(DeviceAddressRangePlanner.Evaluate(plan, Inputs([0x1003, 0]))));
    }
}
