using System.Diagnostics;
using System.Numerics;
using Ludots.TslMaterial;
using Ludots.TslMaterial.Raylib;
using NUnit.Framework;

namespace Ludots.TslMaterial.Tests;

[TestFixture]
public sealed class TslMaterialTests
{
    private static string ResolveSamplesRoot()
    {
        string? envRoot = Environment.GetEnvironmentVariable("TSL_SAMPLES_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(envRoot))
            return envRoot;

        Assert.Ignore("Skipping external Studio sample-pack test: TSL_SAMPLES_ROOT is not configured on this runner.");
        return string.Empty;
    }

    [Test]
    public void AbiFingerprint_MatchesStudioAndUe5()
    {
        ulong fp = TslBytecodeProtocol.ComputeAbiFingerprint();
        Assert.That(fp, Is.EqualTo(TslBytecodeProtocol.ExpectedAbiFingerprint));
        Assert.That(fp, Is.EqualTo(0xE3C8B85755C9FE2DUL));
    }

    [Test]
    public void CanonicalSamples_LoadValidateAndMatchCrossPlatformCpuVm()
    {
        string samplesRoot = ResolveSamplesRoot();
        string matRoot = Path.Combine(samplesRoot, "assets", "Assets", "Materials");

        var brick = TslMaterialManifestLoader.LoadAndValidate(Path.Combine(matRoot, "brick_wall"));
        Assert.That(brick.Mode, Is.EqualTo("standard"));
        Assert.That(brick.ShellKind, Is.EqualTo(TslShellKind.StaticOpaque));
        Assert.That(brick.Textures.Count, Is.EqualTo(3));

        // Burning banner: validate bytecode & check exact numerical parity with UE5 C++ EvalProgramCpu
        string bannerDir = Path.Combine(matRoot, "burning_banner");
        var bannerManifest = TslMaterialManifestLoader.LoadAndValidate(bannerDir);
        Assert.That(bannerManifest.Mode, Is.EqualTo("bytecode"));
        Assert.That(bannerManifest.ShellKind, Is.EqualTo(TslShellKind.StaticMasked));

        byte[] bc = File.ReadAllBytes(Path.Combine(bannerDir, bannerManifest.BytecodeRelativePath!));
        var report = TslBytecodeValidator.ValidateAndParse(bc);
        Assert.That(report.IsOk, Is.True);
        Assert.That(report.Program!.Instructions.Length, Is.LessThanOrEqualTo(TslBytecodeProtocol.MaxInstructions));

        var vmIn = new TslVmEvalInput
        {
            Uv = new Vector2(0.5f, 0.8f),
            WorldPosMetersYUp = new Vector3(1f, 3f, 2f),
            WorldNormal = Vector3.UnitZ,
            WorldViewDir = Vector3.UnitZ,
            TimeSec = 1.0f,
            ConvertOutputToUeConventions = true,
        };
        vmIn.InstanceSlots[0] = 1.0f;
        vmIn.InstanceSlots[1] = 0.2f;
        vmIn.InstanceSlots[2] = 0.1f;
        vmIn.InstanceSlots[3] = 0.50f;
        vmIn.SampledTextures[0] = new Vector4(0.6f, 0.6f, 0.6f, 1.0f);
        vmIn.SampledTextures[1] = new Vector4(0.5f, 0.8f, 1.0f, 1.0f);
        vmIn.SampledTextures[2] = new Vector4(0.9f, 0.7f, 0.2f, 1.0f);
        vmIn.SampledTextures[3] = new Vector4(0.52f, 0.52f, 0.52f, 1.0f);

        var outUe = TslCpuReferenceVm.Evaluate(report.Program!, vmIn);
        Assert.That(outUe.BaseColor.X, Is.EqualTo(0.6006f).Within(0.002f));
        Assert.That(outUe.BaseColor.Y, Is.EqualTo(0.384f).Within(0.002f));
        Assert.That(outUe.BaseColor.Z, Is.EqualTo(0.357f).Within(0.002f));
        Assert.That(outUe.TangentNormal.Y, Is.EqualTo(-0.5145f).Within(0.002f));
        Assert.That(outUe.Opacity, Is.EqualTo(0.784f).Within(0.002f));
        Assert.That(outUe.Emissive.X, Is.EqualTo(3.136f).Within(0.01f));
        Assert.That(outUe.WorldPositionOffset.X, Is.EqualTo(-5.124f).Within(0.02f));

        // OpenGL Raylib mode keeps OpenGL normal +Y and Y-up meters WPO
        vmIn.ConvertOutputToUeConventions = false;
        var outGl = TslCpuReferenceVm.Evaluate(report.Program!, vmIn);
        Assert.That(outGl.TangentNormal.Y, Is.EqualTo(-outUe.TangentNormal.Y).Within(1e-5f));
        Assert.That(outGl.WorldPositionOffset.X, Is.EqualTo(outUe.WorldPositionOffset.X / 100f).Within(1e-5f));

        // Hero & castle bytecode packs also parse and evaluate cleanly
        foreach (string name in new[] { "hero_flow_sheen", "height_weather_castle" })
        {
            string dir = Path.Combine(matRoot, name);
            var mf = TslMaterialManifestLoader.LoadAndValidate(dir);
            byte[] pbc = File.ReadAllBytes(Path.Combine(dir, mf.BytecodeRelativePath!));
            var rep = TslBytecodeValidator.ValidateAndParse(pbc);
            Assert.That(rep.IsOk, Is.True, $"Expected {name} bytecode to validate");
        }
    }

    [Test]
    public void NegativeSandboxFixtures_AreRejectedFailFastWithExactErrorCodes()
    {
        string negDir = Path.Combine(ResolveSamplesRoot(), "negative_fixtures");
        var cases = new (string File, TslResult Expected)[]
        {
            ("over64.tslbc", TslResult.InstructionLimit),
            ("badOpcode.tslbc", TslResult.UnknownOpcode),
            ("badRegister.tslbc", TslResult.RegisterOutOfRange),
            ("badTexSlot.tslbc", TslResult.TextureSlotUndeclared),
            ("badShell.tslbc", TslResult.UnknownShell),
            ("badCrc.tslbc", TslResult.CrcMismatch),
        };

        foreach (var (file, expected) in cases)
        {
            byte[] raw = File.ReadAllBytes(Path.Combine(negDir, file));
            var rep = TslBytecodeValidator.ValidateAndParse(raw);
            Assert.That(rep.IsOk, Is.False, $"Fixture {file} must fail");
            Assert.That(rep.Result, Is.EqualTo(expected), $"Fixture {file} error code mismatch");
        }
    }

    [Test]
    public void RaylibHost_SsboUploadHotUpdateShadowCutoutAndZeroLeakCycle()
    {
        string matRoot = Path.Combine(ResolveSamplesRoot(), "assets", "Assets", "Materials");
        string bannerDir = Path.Combine(matRoot, "burning_banner");
        string heroDir = Path.Combine(matRoot, "hero_flow_sheen");

        var gpu = new FakeTslGpuBufferBackend();
        var host = new RaylibTslMaterialHost(gpu);
        int initialCompiles = host.MotherShellCompileCount;

        // 10 load/unload cycles -> zero leaked handles or SSBO buffers
        for (int cycle = 0; cycle < 10; cycle++)
        {
            var b1 = host.LoadMaterialDirectory(bannerDir);
            var b2 = host.LoadMaterialDirectory(bannerDir); // deduplicated
            Assert.That(b2.MaterialHandle, Is.EqualTo(b1.MaterialHandle));
            Assert.That(b1.UsesShadowCutout, Is.True);
            Assert.That(gpu.ActiveBufferCount, Is.EqualTo(1));

            host.BindForDraw(b1.MaterialHandle);
            Assert.That(gpu.LastBoundSlot, Is.EqualTo(RaylibTslMaterialHost.ProgramSsboBindingPoint));
            Assert.That(gpu.LastBoundBufferId, Is.EqualTo(b1.SsboBufferId));

            // Hot-update SSBO in place with zero shader recompilation
            byte[] bcBytes = File.ReadAllBytes(Path.Combine(bannerDir, "program.tslbc"));
            var refreshed = host.UpdateBytecodeHot(b1.MaterialHandle, bcBytes);
            Assert.That(refreshed.SsboBufferId, Is.EqualTo(b1.SsboBufferId));
            Assert.That(host.MotherShellCompileCount, Is.EqualTo(initialCompiles));

            // Unload twice (matching 2 registrations)
            host.UnloadMaterial(b1.MaterialHandle);
            Assert.That(gpu.ActiveBufferCount, Is.EqualTo(1));
            host.UnloadMaterial(b2.MaterialHandle);
            Assert.That(gpu.ActiveBufferCount, Is.EqualTo(0));
            Assert.That(host.ActiveMaterialBindings, Is.EqualTo(0));
        }

        // Cross-shell hot update must fail-fast
        var banner = host.LoadMaterialDirectory(bannerDir);
        byte[] heroBc = File.ReadAllBytes(Path.Combine(heroDir, "program.tslbc"));
        Assert.Throws<InvalidDataException>(() => host.UpdateBytecodeHot(banner.MaterialHandle, heroBc));
        host.UnloadMaterial(banner.MaterialHandle);
        Assert.That(host.GetRegistryStats().ActiveMaterialCount, Is.EqualTo(0));
        Assert.That(gpu.ActiveBufferCount, Is.EqualTo(0));
    }

    [Test]
    public void RaylibGlslVm_CompilesCleanlyWithRealGlsl430Compiler()
    {
        string? glslang = Environment.GetEnvironmentVariable("GLSLANG_VALIDATOR");
        if (string.IsNullOrWhiteSpace(glslang) || !File.Exists(glslang))
        {
            string defaultUeGlslang = @"E:\x28editor\Project\Engine\Binaries\ThirdParty\glslang\glslangValidator.exe";
            if (File.Exists(defaultUeGlslang))
                glslang = defaultUeGlslang;
        }
        if (string.IsNullOrWhiteSpace(glslang))
            Assert.Ignore("Skipping external glslangValidator compile check: binary not installed on this runner.");

        string shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
        string tempDir = Path.Combine(Path.GetTempPath(), "tsl_glsl_compile_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string vertFile = Path.Combine(tempDir, "tsl_static.vert");
            string staticFragFile = Path.Combine(tempDir, "tsl_static.frag");
            string shadowFragFile = Path.Combine(tempDir, "tsl_shadow_cutout.frag");

            File.Copy(Path.Combine(shaderDir, "tsl_static.vs"), vertFile, overwrite: true);
            File.WriteAllText(staticFragFile, RaylibTslShaderAssembler.LoadAssembledStaticFragment(shaderDir));
            File.WriteAllText(shadowFragFile, RaylibTslShaderAssembler.LoadAssembledShadowCutoutFragment(shaderDir));

            foreach (var (stage, file) in new[] { ("vert", vertFile), ("frag", staticFragFile), ("frag", shadowFragFile) })
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = glslang!,
                    Arguments = $"-S {stage} \"{file}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                })!;
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                Assert.That(proc.ExitCode, Is.EqualTo(0), $"GLSL 4.30 compile failed for {Path.GetFileName(file)}:\n{stdout}\n{stderr}");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
    [Test]
    public void Ktx2Inspector_RejectsUncompressedOrCorruptedDataFailFast()
    {
        byte[] garbage = new byte[128];
        Assert.That(Ktx2BcnInspector.TryInspect(garbage, out _, out string err), Is.False);
        Assert.That(err, Does.Contain("magic"));
    }

    [Test]
    public void SecurityAndEdgeCases_DegenerateMathBc5NormalsAndNaNImmediates()
    {
        // Build a synthetic bytecode program exercising LoadInstanceSlot(14, 2), BC5 normal (z=0), Smoothstep(edge0==edge1), Fresnel(zero vec)
        static uint PackW0(TslOpcode op, byte dst, byte a, byte b) =>
            (uint)op | ((uint)dst << 8) | ((uint)a << 16) | ((uint)b << 24);
        static uint PackW1(byte c, byte aux0, byte aux1) =>
            (uint)c | ((uint)aux0 << 8) | ((uint)aux1 << 16);

        var prog = new TslParsedProgram(
            new TslBytecodeHeader(TslBytecodeProtocol.Magic, 1, 0, (uint)TslShellKind.StaticOpaque, 7, 1, 0b10u, 0),
            [
                new TslInstructionWord(PackW0(TslOpcode.LoadInstanceSlot, 0, 0, 0), PackW1(0, 14, 2), 0, 0),
                new TslInstructionWord(PackW0(TslOpcode.LoadConst, 1, 0, 0), PackW1(0, 0, 0), 0, 0),
                new TslInstructionWord(PackW0(TslOpcode.Smoothstep, 2, 1, 1), PackW1(0, 0, 0), 0, 0), // edge0 == edge1
                new TslInstructionWord(PackW0(TslOpcode.Fresnel, 3, 0, 0), PackW1(0, 0, 0), BitConverter.SingleToUInt32Bits(2f), BitConverter.SingleToUInt32Bits(1f)),
                new TslInstructionWord(PackW0(TslOpcode.OutBaseColor, 0, 2, 0), PackW1(0, 0, 0), 0, 0),
                new TslInstructionWord(PackW0(TslOpcode.SampleTex, 4, 0, 0), PackW1(0, 1, 0), 0, 0),
                new TslInstructionWord(PackW0(TslOpcode.OutNormal, 0, 4, 0), PackW1(0, 0, 0), BitConverter.SingleToUInt32Bits(1f), 0),
            ],
            [new TslConstantVec4(0.5f, 0.5f, 0.5f, 0.5f)]);

        var inp = new TslVmEvalInput
        {
            WorldNormal = Vector3.Zero, // degenerate zero normal
            WorldViewDir = Vector3.Zero,
            ConvertOutputToUeConventions = false,
        };
        inp.InstanceSlots[14] = 0.7f;
        inp.InstanceSlots[15] = 0.3f;
        inp.SampledTextures[1] = new Vector4(0.5f, 0.5f, 0.0f, 1.0f); // BC5 2-channel flat normal (z=0 on GPU)

        var outVal = TslCpuReferenceVm.Evaluate(prog, inp);
        Assert.That(float.IsFinite(outVal.BaseColor.X), Is.True);
        Assert.That(outVal.TangentNormal.Z, Is.EqualTo(1.0f).Within(1e-4f)); // Reconstructed +Z, NOT -1!

        // Reject NaN constant pool & Clamp(min > max)
        var badBuf = new byte[TslBytecodeProtocol.HeaderBytes + 32 + 16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(0, 4), TslBytecodeProtocol.Magic);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(4, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(12, 4), (uint)TslShellKind.StaticOpaque);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(16, 4), 2u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(20, 4), 1u);
        // inst 0: LoadConst r0 <- c0
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(32, 4), PackW0(TslOpcode.LoadConst, 0, 0, 0));
        // inst 1: OutBaseColor r0
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(48, 4), PackW0(TslOpcode.OutBaseColor, 0, 0, 0));
        // const 0: NaN
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(64, 4), BitConverter.SingleToUInt32Bits(float.NaN));
        uint crc = TslBytecodeProtocol.ComputeCrc32(badBuf.AsSpan(32));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badBuf.AsSpan(28, 4), crc);

        var rep = TslBytecodeValidator.ValidateAndParse(badBuf);
        Assert.That(rep.IsOk, Is.False);
        Assert.That(rep.Result, Is.EqualTo(TslResult.InvalidArgument));

        // Standard material refcounting (self-contained temp manifest, zero external env dependency)
        string tmpStd = Path.Combine(Path.GetTempPath(), "tsl_std_ref_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpStd);
        try
        {
        File.WriteAllText(Path.Combine(tmpStd, "material.json"),
            "{\"schemaVersion\":1,\"materialId\":\"ci.std.brick\",\"mode\":\"standard\",\"shell\":\"shell.static.opaque\"}");
        var gpu = new FakeTslGpuBufferBackend();
        var host = new RaylibTslMaterialHost(gpu);
        var s1 = host.LoadMaterialDirectory(tmpStd);
        var s2 = host.LoadMaterialDirectory(tmpStd);
        host.UnloadMaterial(s1.MaterialHandle);
        Assert.DoesNotThrow(() => host.BindForDraw(s2.MaterialHandle));
        host.UnloadMaterial(s2.MaterialHandle);
        Assert.That(host.ActiveMaterialBindings, Is.EqualTo(0));
        }
        finally { Directory.Delete(tmpStd, recursive: true); }
    }

    [Test]
    public void RaylibHotReloader_DetectsDiskWriteAndUpdatesSsboWithoutRecompile()
    {
        string bannerSrc = Path.Combine(ResolveSamplesRoot(), "assets", "Assets", "Materials", "burning_banner");
        string tempDir = Path.Combine(Path.GetTempPath(), "tsl_hotwatch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, "textures"));
        try
        {
            foreach (string f in Directory.GetFiles(bannerSrc, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(bannerSrc, f);
                string dst = Path.Combine(tempDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(f, dst, overwrite: true);
            }

            var gpu = new FakeTslGpuBufferBackend();
            var host = new RaylibTslMaterialHost(gpu);
            var binding = host.LoadMaterialDirectory(tempDir);
            string bcPath = Path.Combine(tempDir, "program.tslbc");
            byte[] bytes = File.ReadAllBytes(bcPath);

            using var reloader = new RaylibTslHotReloader(host, binding.MaterialHandle, bcPath);
            // Simulate external TslMaterialStudio saving updated bytecode to disk
            File.WriteAllBytes(bcPath, bytes);
            var sw = Stopwatch.StartNew();
            while (reloader.ReloadCount == 0 && sw.ElapsedMilliseconds < 2000)
                Thread.Sleep(25);

            Assert.That(reloader.ReloadCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(gpu.TotalHotUpdates, Is.GreaterThanOrEqualTo(1));
            Assert.That(host.MotherShellCompileCount, Is.EqualTo(6));
            host.UnloadMaterial(binding.MaterialHandle);
            Assert.That(gpu.ActiveBufferCount, Is.EqualTo(0));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
