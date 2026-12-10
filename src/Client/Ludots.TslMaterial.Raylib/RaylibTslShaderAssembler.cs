namespace Ludots.TslMaterial.Raylib;

public static class RaylibTslShaderAssembler
{
    private const string IncludeMarker = "// #TSL_VM_INCLUDE";

    public static string AssembleFragmentShader(string templateSource, string vmIncludeSource)
    {
        if (!templateSource.Contains(IncludeMarker, StringComparison.Ordinal))
            throw new InvalidDataException($"Shader template missing '{IncludeMarker}'.");

        return templateSource.Replace(IncludeMarker, vmIncludeSource, StringComparison.Ordinal);
    }

    public static string LoadAssembledStaticFragment(string shaderDirectory)
    {
        string vm = File.ReadAllText(Path.Combine(shaderDirectory, "tsl_vm_eval.glsl"));
        string fs = File.ReadAllText(Path.Combine(shaderDirectory, "tsl_static.fs"));
        return AssembleFragmentShader(fs, vm);
    }

    public static string LoadAssembledShadowCutoutFragment(string shaderDirectory)
    {
        string vm = File.ReadAllText(Path.Combine(shaderDirectory, "tsl_vm_eval.glsl"));
        string fs = File.ReadAllText(Path.Combine(shaderDirectory, "tsl_shadow_cutout.fs"));
        return AssembleFragmentShader(fs, vm);
    }
}
