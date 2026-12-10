using System.Numerics;

namespace Ludots.TslMaterial;

public sealed class TslVmEvalInput
{
    public Vector2 Uv { get; set; }
    public Vector3 WorldPosMetersYUp { get; set; }
    public Vector3 WorldNormal { get; set; } = Vector3.UnitZ;
    public Vector3 WorldViewDir { get; set; } = Vector3.UnitZ;
    public float TimeSec { get; set; }
    public float[] InstanceSlots { get; } = new float[TslBytecodeProtocol.MaxInstanceSlots];
    public Vector4[] SampledTextures { get; } = new Vector4[TslBytecodeProtocol.MaxTextureSlots];
    public bool ConvertOutputToUeConventions { get; set; }
}

public struct TslVmEvalOutput
{
    public Vector3 BaseColor;
    public Vector3 TangentNormal; // OpenGL by default; DirectX Y-flipped when ConvertOutputToUeConventions == true
    public float Ao;
    public float Roughness;
    public float Metallic;
    public Vector3 Emissive;
    public float Opacity;
    public Vector3 WorldPositionOffset; // Y-up meters by default; UE Z-up cm when ConvertOutputToUeConventions == true
}

public static class TslCpuReferenceVm
{
    private static float Saturate(float v) => Math.Clamp(v, 0f, 1f);

    private static float Smoothstep(float e0, float e1, float x)
    {
        float denom = e1 - e0;
        if (MathF.Abs(denom) < 1e-6f)
            return x >= e1 ? 1f : 0f;
        float t = Saturate((x - e0) / denom);
        return t * t * (3f - 2f * t);
    }

    public static TslVmEvalOutput Evaluate(TslParsedProgram program, TslVmEvalInput input)
    {
        var output = new TslVmEvalOutput
        {
            BaseColor = Vector3.Zero,
            TangentNormal = new Vector3(0f, 0f, 1f),
            Ao = 1f,
            Roughness = 0.5f,
            Metallic = 0f,
            Emissive = Vector3.Zero,
            Opacity = 1f,
            WorldPositionOffset = Vector3.Zero,
        };

        var regs = new Vector4[TslBytecodeProtocol.MaxRegisters];
        int count = Math.Min(program.Instructions.Length, TslBytecodeProtocol.MaxInstructions);

        for (int pc = 0; pc < count; pc++)
        {
            var inst = program.Instructions[pc];
            int dst = inst.Dst & 15;
            Vector4 a = regs[inst.SrcA & 15];
            Vector4 b = regs[inst.SrcB & 15];
            Vector4 c = regs[inst.SrcC & 15];
            float imm0 = inst.Imm0;
            float imm1 = inst.Imm1;

            switch (inst.Opcode)
            {
                case TslOpcode.LoadConst:
                {
                    var k = program.Constants[inst.Aux0];
                    regs[dst] = new Vector4(k.X, k.Y, k.Z, k.W);
                    break;
                }
                case TslOpcode.LoadUv:
                    regs[dst] = new Vector4(input.Uv.X, input.Uv.Y, 0f, 0f);
                    break;
                case TslOpcode.LoadWorldPos:
                    regs[dst] = new Vector4(input.WorldPosMetersYUp, 1f);
                    break;
                case TslOpcode.LoadTime:
                    regs[dst] = new Vector4(
                        input.TimeSec,
                        MathF.Sin(input.TimeSec),
                        MathF.Cos(input.TimeSec),
                        input.TimeSec - MathF.Floor(input.TimeSec));
                    break;
                case TslOpcode.LoadInstanceSlot:
                {
                    int bIdx = inst.Aux0;
                    if (inst.Aux1 <= 1)
                    {
                        float v = input.InstanceSlots[bIdx];
                        regs[dst] = new Vector4(v, v, v, v);
                    }
                    else if (inst.Aux1 == 3)
                    {
                        regs[dst] = new Vector4(
                            input.InstanceSlots[bIdx],
                            input.InstanceSlots[bIdx + 1],
                            input.InstanceSlots[bIdx + 2],
                            1f);
                    }
                    else
                    {
                        regs[dst] = new Vector4(
                            input.InstanceSlots[bIdx],
                            input.InstanceSlots[bIdx + 1],
                            input.InstanceSlots[bIdx + 2],
                            input.InstanceSlots[bIdx + 3]);
                    }
                    break;
                }
                case TslOpcode.SampleTex:
                    regs[dst] = input.SampledTextures[inst.Aux0];
                    break;
                case TslOpcode.UvTransform:
                    regs[dst] = new Vector4(
                        a.X * b.X + b.Z + c.X * input.TimeSec,
                        a.Y * b.Y + b.W + c.Y * input.TimeSec,
                        0f,
                        0f);
                    break;
                case TslOpcode.Add:
                    regs[dst] = a + b;
                    break;
                case TslOpcode.Sub:
                    regs[dst] = a - b;
                    break;
                case TslOpcode.Mul:
                    regs[dst] = a * b;
                    break;
                case TslOpcode.Mad:
                    regs[dst] = a * b + c;
                    break;
                case TslOpcode.Lerp:
                {
                    Vector4 t = inst.Aux0 != 0 ? new Vector4(c.X) : c;
                    regs[dst] = a + (b - a) * t;
                    break;
                }
                case TslOpcode.Clamp:
                    regs[dst] = Vector4.Clamp(a, new Vector4(imm0), new Vector4(imm1));
                    break;
                case TslOpcode.Smoothstep:
                    regs[dst] = new Vector4(
                        Smoothstep(a.X, b.X, c.X),
                        Smoothstep(a.Y, b.Y, c.Y),
                        Smoothstep(a.Z, b.Z, c.Z),
                        Smoothstep(a.W, b.W, c.W));
                    break;
                case TslOpcode.Fresnel:
                {
                    Vector3 n = Vector3.Normalize(input.WorldNormal);
                    Vector3 v = Vector3.Normalize(input.WorldViewDir);
                    float ndotv = Saturate(Vector3.Dot(n, v));
                    float f = MathF.Pow(MathF.Max(1f - ndotv, 0f), MathF.Max(imm0, 0.001f)) * imm1;
                    regs[dst] = new Vector4(f, f, f, 1f);
                    break;
                }
                case TslOpcode.SinCos:
                {
                    float angle = a.X * imm0 + imm1;
                    regs[dst] = new Vector4(MathF.Sin(angle), MathF.Cos(angle), 0f, 0f);
                    break;
                }
                case TslOpcode.SplatChannel:
                {
                    float ch = inst.Aux0 switch { 0 => a.X, 1 => a.Y, 2 => a.Z, _ => a.W };
                    regs[dst] = new Vector4(ch, ch, ch, ch);
                    break;
                }
                case TslOpcode.OutBaseColor:
                    output.BaseColor = Vector3.Max(new Vector3(a.X, a.Y, a.Z), Vector3.Zero);
                    break;
                case TslOpcode.OutNormal:
                {
                    var n = new Vector3(
                        (a.X * 2f - 1f) * imm0,
                        (a.Y * 2f - 1f) * imm0,
                        a.Z * 2f - 1f);
                    if (input.ConvertOutputToUeConventions)
                        n.Y = -n.Y;
                    output.TangentNormal = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitZ;
                    break;
                }
                case TslOpcode.OutOrm:
                    output.Ao = Saturate(a.X);
                    output.Roughness = Saturate(a.Y * imm0);
                    output.Metallic = Saturate(a.Z * imm1);
                    break;
                case TslOpcode.OutEmissive:
                    output.Emissive = Vector3.Max(new Vector3(a.X, a.Y, a.Z), Vector3.Zero);
                    break;
                case TslOpcode.OutOpacityWpo:
                    if ((inst.Aux0 & 1) != 0)
                        output.Opacity = Saturate(a.X);
                    if ((inst.Aux0 & 2) != 0)
                    {
                        var wpoMeters = new Vector3(b.X, b.Y, b.Z) * imm0;
                        output.WorldPositionOffset = input.ConvertOutputToUeConventions
                            ? new Vector3(wpoMeters.X, wpoMeters.Z, wpoMeters.Y) * 100f
                            : wpoMeters;
                    }
                    break;
            }
        }

        return output;
    }
}
