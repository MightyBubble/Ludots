#version 430 core

in vec2 fragTexCoord;
in vec3 fragWorldPos;
in vec3 fragWorldNormal;

uniform vec3 uViewPos;
uniform float uTslAlphaCutoff;

// #TSL_VM_INCLUDE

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
    if (mat.opacity < uTslAlphaCutoff)
    {
        discard;
    }
}
