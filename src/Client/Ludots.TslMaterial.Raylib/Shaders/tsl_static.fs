#version 430 core

in vec2 fragTexCoord;
in vec3 fragWorldPos;
in vec3 fragWorldNormal;
in vec4 fragWorldTangent;

uniform vec3 uViewPos;
uniform vec3 uSunDir;
uniform vec3 uSunColor;
uniform vec3 uAmbientColor;
uniform int uTslMasked;
uniform float uTslAlphaCutoff;

// Include body of tsl_vm_eval.glsl at shader assembly time via RaylibTslShaderAssembler
// #TSL_VM_INCLUDE

out vec4 finalColor;

void main()
{
    TslVmInput inp;
    inp.uv = fragTexCoord;
    inp.ddxUv = dFdx(fragTexCoord);
    inp.ddyUv = dFdy(fragTexCoord);
    inp.worldPosMetersYUp = fragWorldPos;
    inp.worldNormal = normalize(fragWorldNormal);
    inp.worldViewDir = normalize(uViewPos - fragWorldPos);

    TslVmOutput mat = evalTslMaterialBytecode(inp);
    if (uTslMasked != 0 && mat.opacity < uTslAlphaCutoff)
    {
        discard;
    }

    vec3 N = normalize(fragWorldNormal);
    vec3 T = normalize(fragWorldTangent.xyz - dot(fragWorldTangent.xyz, N) * N);
    vec3 B = cross(N, T) * fragWorldTangent.w;
    mat3 tbn = mat3(T, B, N);
    vec3 worldN = normalize(tbn * mat.tangentNormalGl);

    vec3 L = normalize(uSunDir);
    vec3 V = inp.worldViewDir;
    vec3 H = normalize(L + V);

    float ndotl = max(dot(worldN, L), 0.0);
    float ndoth = max(dot(worldN, H), 0.0);
    float specPow = mix(128.0, 4.0, mat.roughness);
    float spec = pow(ndoth, specPow) * mix(0.04, 1.0, mat.metallic);

    vec3 diffuse = mat.baseColor * (1.0 - mat.metallic) * (uAmbientColor * mat.ao + uSunColor * ndotl);
    vec3 specular = mix(vec3(0.04), mat.baseColor, mat.metallic) * uSunColor * spec;
    vec3 linearRgb = diffuse + specular + mat.emissive;

    // ACES filmic approximation + linear-to-sRGB
    vec3 mapped = (linearRgb * (2.51 * linearRgb + 0.03)) / (linearRgb * (2.43 * linearRgb + 0.59) + 0.14);
    vec3 srgb = pow(clamp(mapped, 0.0, 1.0), vec3(1.0 / 2.2));
    finalColor = vec4(srgb, mat.opacity);
}
