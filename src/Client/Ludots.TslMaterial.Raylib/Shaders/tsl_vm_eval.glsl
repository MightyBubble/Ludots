// Cross-platform TSL Material Bytecode VM (OpenGL 4.30 GLSL for Raylib).
// Matches X28TslMaterial/Shaders/Private/TslMaterialVm.ush opcode-for-opcode (22 opcodes).

#define TSL_MAX_INSTRUCTIONS 64u
#define TSL_MAX_REGISTERS    16u
#define TSL_MAX_CONSTANTS    32u
#define TSL_MAX_TEX_SLOTS    6u
#define TSL_MAX_INST_SLOTS   16u

#define TSL_OP_LOAD_CONST        1u
#define TSL_OP_LOAD_UV           2u
#define TSL_OP_LOAD_WORLD_POS    3u
#define TSL_OP_LOAD_TIME         4u
#define TSL_OP_LOAD_INST_SLOT    5u
#define TSL_OP_SAMPLE_TEX        6u
#define TSL_OP_UV_TRANSFORM      7u
#define TSL_OP_ADD               8u
#define TSL_OP_SUB               9u
#define TSL_OP_MUL               10u
#define TSL_OP_MAD               11u
#define TSL_OP_LERP              12u
#define TSL_OP_CLAMP             13u
#define TSL_OP_SMOOTHSTEP        14u
#define TSL_OP_FRESNEL           15u
#define TSL_OP_SINCOS            16u
#define TSL_OP_OUT_BASECOLOR     17u
#define TSL_OP_OUT_NORMAL        18u
#define TSL_OP_OUT_ORM           19u
#define TSL_OP_OUT_EMISSIVE      20u
#define TSL_OP_OUT_OPACITY_WPO   21u
#define TSL_OP_SPLAT_CHANNEL     22u

layout(std430, binding = 4) readonly buffer TslProgramBuffer
{
    uvec4 words[];
} tslProgram;

uniform uint uTslInstructionCount;
uniform uint uTslConstantCount;
uniform float uTslTimeSec;
uniform float uTslInstanceSlots[TSL_MAX_INST_SLOTS];

uniform sampler2D uTslTex0;
uniform sampler2D uTslTex1;
uniform sampler2D uTslTex2;
uniform sampler2D uTslTex3;
uniform sampler2D uTslTex4;
uniform sampler2D uTslTex5;

struct TslVmInput
{
    vec2 uv;
    vec2 ddxUv;
    vec2 ddyUv;
    vec3 worldPosMetersYUp;
    vec3 worldNormal;
    vec3 worldViewDir;
};

struct TslVmOutput
{
    vec3 baseColor;
    vec3 tangentNormalGl;
    float ao;
    float roughness;
    float metallic;
    vec3 emissive;
    float opacity;
    vec3 worldPositionOffsetMeters;
};

vec3 tslSafeNormalize(vec3 v)
{
    float lenSq = dot(v, v);
    return (lenSq > 1e-8) ? (v * inversesqrt(lenSq)) : vec3(0.0, 0.0, 1.0);
}

float tslSafeSmoothstepScalar(float e0, float e1, float x)
{
    float denom = e1 - e0;
    if (abs(denom) < 1e-6)
    {
        return (x >= e1) ? 1.0 : 0.0;
    }
    float t = clamp((x - e0) / denom, 0.0, 1.0);
    return t * t * (3.0 - 2.0 * t);
}

vec4 tslSafeSmoothstep4(vec4 e0, vec4 e1, vec4 x)
{
    return vec4(
        tslSafeSmoothstepScalar(e0.x, e1.x, x.x),
        tslSafeSmoothstepScalar(e0.y, e1.y, x.y),
        tslSafeSmoothstepScalar(e0.z, e1.z, x.z),
        tslSafeSmoothstepScalar(e0.w, e1.w, x.w));
}

vec4 tslSampleSlotGrad(uint slot, vec2 uv, vec2 ddxUv, vec2 ddyUv)
{
    switch (slot)
    {
        case 0u: return textureGrad(uTslTex0, uv, ddxUv, ddyUv);
        case 1u: return textureGrad(uTslTex1, uv, ddxUv, ddyUv);
        case 2u: return textureGrad(uTslTex2, uv, ddxUv, ddyUv);
        case 3u: return textureGrad(uTslTex3, uv, ddxUv, ddyUv);
        case 4u: return textureGrad(uTslTex4, uv, ddxUv, ddyUv);
        case 5u: return textureGrad(uTslTex5, uv, ddxUv, ddyUv);
        default: return vec4(0.0, 0.0, 0.0, 1.0);
    }
}

TslVmOutput evalTslMaterialBytecode(TslVmInput inp)
{
    TslVmOutput outVal;
    outVal.baseColor = vec3(0.0);
    outVal.tangentNormalGl = vec3(0.0, 0.0, 1.0);
    outVal.ao = 1.0;
    outVal.roughness = 0.5;
    outVal.metallic = 0.0;
    outVal.emissive = vec3(0.0);
    outVal.opacity = 1.0;
    outVal.worldPositionOffsetMeters = vec3(0.0);

    vec4 regs[TSL_MAX_REGISTERS];
    for (uint r = 0u; r < TSL_MAX_REGISTERS; ++r)
    {
        regs[r] = vec4(0.0);
    }

    uint safeCount = min(uTslInstructionCount, TSL_MAX_INSTRUCTIONS);

    for (uint pc = 0u; pc < safeCount; ++pc)
    {
        uvec4 inst = tslProgram.words[pc];
        uint op   = (inst.x) & 0xFFu;
        uint dst  = (inst.x >> 8u) & 0xFFu;
        uint srcA = (inst.x >> 16u) & 0xFFu;
        uint srcB = (inst.x >> 24u) & 0xFFu;
        uint srcC = (inst.y) & 0xFFu;
        uint aux0 = (inst.y >> 8u) & 0xFFu;
        uint aux1 = (inst.y >> 16u) & 0xFFu;
        float imm0 = uintBitsToFloat(inst.z);
        float imm1 = uintBitsToFloat(inst.w);

        uint safeDst = dst & 15u;
        vec4 A = regs[srcA & 15u];
        vec4 B = regs[srcB & 15u];
        vec4 C = regs[srcC & 15u];

        switch (op)
        {
            case TSL_OP_LOAD_CONST:
            {
                uint cIdx = min(aux0, max(uTslConstantCount, 1u) - 1u);
                regs[safeDst] = uintBitsToFloat(tslProgram.words[safeCount + cIdx]);
                break;
            }
            case TSL_OP_LOAD_UV:
                regs[safeDst] = vec4(inp.uv.x, inp.uv.y, 0.0, 0.0);
                break;
            case TSL_OP_LOAD_WORLD_POS:
                regs[safeDst] = vec4(inp.worldPosMetersYUp, 1.0);
                break;
            case TSL_OP_LOAD_TIME:
                regs[safeDst] = vec4(uTslTimeSec, sin(uTslTimeSec), cos(uTslTimeSec), fract(uTslTimeSec));
                break;
            case TSL_OP_LOAD_INST_SLOT:
            {
                uint baseIdx = min(aux0, TSL_MAX_INST_SLOTS - 1u);
                if (aux1 <= 1u)
                {
                    float v = uTslInstanceSlots[baseIdx];
                    regs[safeDst] = vec4(v, v, v, v);
                }
                else if (aux1 == 2u)
                {
                    regs[safeDst] = vec4(
                        uTslInstanceSlots[min(baseIdx + 0u, TSL_MAX_INST_SLOTS - 1u)],
                        uTslInstanceSlots[min(baseIdx + 1u, TSL_MAX_INST_SLOTS - 1u)],
                        0.0,
                        1.0);
                }
                else if (aux1 == 3u)
                {
                    regs[safeDst] = vec4(
                        uTslInstanceSlots[min(baseIdx + 0u, TSL_MAX_INST_SLOTS - 1u)],
                        uTslInstanceSlots[min(baseIdx + 1u, TSL_MAX_INST_SLOTS - 1u)],
                        uTslInstanceSlots[min(baseIdx + 2u, TSL_MAX_INST_SLOTS - 1u)],
                        1.0);
                }
                else
                {
                    regs[safeDst] = vec4(
                        uTslInstanceSlots[min(baseIdx + 0u, TSL_MAX_INST_SLOTS - 1u)],
                        uTslInstanceSlots[min(baseIdx + 1u, TSL_MAX_INST_SLOTS - 1u)],
                        uTslInstanceSlots[min(baseIdx + 2u, TSL_MAX_INST_SLOTS - 1u)],
                        uTslInstanceSlots[min(baseIdx + 3u, TSL_MAX_INST_SLOTS - 1u)]);
                }
                break;
            }
            case TSL_OP_SAMPLE_TEX:
                regs[safeDst] = tslSampleSlotGrad(aux0, A.xy, inp.ddxUv, inp.ddyUv);
                break;
            case TSL_OP_UV_TRANSFORM:
                regs[safeDst] = vec4(A.xy * B.xy + B.zw + C.xy * uTslTimeSec, 0.0, 0.0);
                break;
            case TSL_OP_ADD: regs[safeDst] = A + B; break;
            case TSL_OP_SUB: regs[safeDst] = A - B; break;
            case TSL_OP_MUL: regs[safeDst] = A * B; break;
            case TSL_OP_MAD: regs[safeDst] = A * B + C; break;
            case TSL_OP_LERP:
                regs[safeDst] = mix(A, B, (aux0 != 0u) ? C.xxxx : C);
                break;
            case TSL_OP_CLAMP:
                regs[safeDst] = clamp(A, vec4(min(imm0, imm1)), vec4(max(imm0, imm1)));
                break;
            case TSL_OP_SMOOTHSTEP:
                regs[safeDst] = tslSafeSmoothstep4(A, B, C);
                break;
            case TSL_OP_FRESNEL:
            {
                float ndotv = clamp(dot(tslSafeNormalize(inp.worldNormal), tslSafeNormalize(inp.worldViewDir)), 0.0, 1.0);
                float f = pow(max(1.0 - ndotv, 0.0), max(imm0, 0.001)) * imm1;
                regs[safeDst] = vec4(f, f, f, 1.0);
                break;
            }
            case TSL_OP_SINCOS:
            {
                float angle = A.x * imm0 + imm1;
                regs[safeDst] = vec4(sin(angle), cos(angle), 0.0, 0.0);
                break;
            }
            case TSL_OP_SPLAT_CHANNEL:
            {
                float ch = (aux0 == 0u) ? A.x : ((aux0 == 1u) ? A.y : ((aux0 == 2u) ? A.z : A.w));
                regs[safeDst] = vec4(ch, ch, ch, ch);
                break;
            }
            case TSL_OP_OUT_BASECOLOR:
                outVal.baseColor = max(A.rgb, vec3(0.0));
                break;
            case TSL_OP_OUT_NORMAL:
            {
                vec2 nxy = (A.rg * 2.0 - 1.0) * imm0;
                float nz = (A.b <= 0.0001) ? sqrt(max(1.0 - dot(nxy, nxy), 0.0)) : (A.b * 2.0 - 1.0);
                outVal.tangentNormalGl = tslSafeNormalize(vec3(nxy.x, nxy.y, nz));
                break;
            }
            case TSL_OP_OUT_ORM:
                outVal.ao = clamp(A.r, 0.0, 1.0);
                outVal.roughness = clamp(A.g * imm0, 0.0, 1.0);
                outVal.metallic = clamp(A.b * imm1, 0.0, 1.0);
                break;
            case TSL_OP_OUT_EMISSIVE:
                outVal.emissive = max(A.rgb, vec3(0.0));
                break;
            case TSL_OP_OUT_OPACITY_WPO:
                if ((aux0 & 1u) != 0u) outVal.opacity = clamp(A.x, 0.0, 1.0);
                if ((aux0 & 2u) != 0u) outVal.worldPositionOffsetMeters = B.xyz * imm0;
                break;
            default:
                break;
        }
    }

    return outVal;
}
