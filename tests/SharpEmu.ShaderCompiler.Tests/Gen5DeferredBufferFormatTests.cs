// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Tests.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.ShaderCompiler.Tests;

// A buffer whose descriptor format is unknown at compile time keeps its formatted accesses:
// the layout carries one word per buffer, and the module reads the descriptor's word 3 at run time.
public sealed class Gen5DeferredBufferFormatTests
{
    private const uint Format32Float = 22;
    private const string RuntimeWord3Variable = "guestBufferWord3";

    // A static descriptor V# whose payload is not readable at compile time: its format is unknown.
    private static Gen5ShaderProgram UnknownFormatProgram(bool d16) => Program(
        MoveScalar(0, 4, 0),
        BufferLoad(4, 4, dwords: 4, formatted: true),
        d16
            ? BufferStore(8, 4, dwords: 2, formatted: true) with { Opcode = "BufferStoreFormatD16Xy" }
            : BufferStore(8, 4, dwords: 4, formatted: true),
        EndProgram(12));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeferredFormatKeepsFormattedAccesses(bool d16)
    {
        var request = Request(UnknownFormatProgram(d16));

        Assert.Equal(1u, request.Bindings.BufferWordCount);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = new SpirvModuleInspector(shader.Spirv);
        Assert.Contains(RuntimeWord3Variable, module.Names.Values);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }

    // A specialization with a real format compiles the same program against a constant
    // descriptor word 3: no runtime buffer words, no runtime word-3 variable.
    [Fact]
    public void AKnownFormatStaysACompileTimeConstant()
    {
        var program = UnknownFormatProgram(d16: false);
        var plan = Extract(program);
        var specialization = ResourceSpecialization.Default(plan.Info);
        specialization.Buffers.Clear();
        specialization.Buffers.AddRange(plan.Info.Buffers
            .Select(_ => new BufferSpecialization(Format32Float, DescriptorConstants.IdentityDestinationSelect)));
        var resources = ResourceMaterializer.ApplyTo(plan, specialization);
        var layout = BindingLayout.Allocate(
            resources.Info,
            BindingLayout.CollectUserDataRegisters(program, 0, 64, plan.Graph.ExcludedUserDataRegisters),
            BindingLayout.UsesGlobalDataShare(program),
            ShaderCompileRequest.RequiresFlattenedTable(plan, resources),
            BindingLayout.ReadsShaderBase(program),
            0,
            usesDispatchThreadLimits: false,
            usesMeshDrawParameters: false,
            callArgumentCount: BindingLayout.CountCallArguments(program),
            callTargetCount: BindingLayout.CountCallTargets(program));
        var request = new ShaderCompileRequest(plan, resources, layout);

        Assert.Equal(0u, layout.BufferWordCount);
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        var module = new SpirvModuleInspector(shader.Spirv);
        Assert.DoesNotContain(RuntimeWord3Variable, module.Names.Values);
        Gen5MipStatisticsTests.ValidateWhenAvailable(shader.Spirv);
    }
}
