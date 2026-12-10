#version 430 core

layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec2 vertexTexCoord;
layout(location = 2) in vec3 vertexNormal;
layout(location = 4) in vec4 vertexTangent;

uniform mat4 mvp;
uniform mat4 matModel;
uniform mat4 matNormal;
uniform vec3 uTslWpoOffsetMeters;

out vec2 fragTexCoord;
out vec3 fragWorldPos;
out vec3 fragWorldNormal;
out vec4 fragWorldTangent;

void main()
{
    vec4 worldPos = matModel * vec4(vertexPosition, 1.0);
    worldPos.xyz += uTslWpoOffsetMeters;
    fragWorldPos = worldPos.xyz;
    fragTexCoord = vertexTexCoord;
    fragWorldNormal = normalize(vec3(matNormal * vec4(vertexNormal, 0.0)));
    fragWorldTangent = vec4(normalize(vec3(matNormal * vec4(vertexTangent.xyz, 0.0))), vertexTangent.w);
    mat4 matViewProj = mvp * inverse(matModel);
    gl_Position = matViewProj * worldPos;
}
