using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>
    /// Lit-model materials use the active pipeline Lit shader. AngelicaLitModel is not assigned.
    /// </summary>
    internal static class LitModelPipelineMaterial
    {
        private static readonly string[] AlbedoProperties = { "_BaseMap", "_BaseColorMap", "_UnlitColorMap", "_MainTex", "_Albedo" };

        internal static Shader FindShader()
        {
            return AngelicaRenderPipeline.Find(
                AngelicaRenderPipeline.HdrpLit,
                AssembledUrpMaterialBuilder.UrpLitShaderName);
        }

        internal static Material Create(string name, bool twoSided, Texture2D texture)
        {
            var shader = FindShader();
            if (shader == null)
                throw new InvalidOperationException(
                    "Pipeline Lit shader is unavailable. Use a URP or HDRP project.");

            var material = new Material(shader)
            {
                name = string.IsNullOrEmpty(name) ? "LitModel" : name
            };
            Apply(material, twoSided, texture);
            return material;
        }

        internal static void Apply(Material material, bool twoSided, Texture2D texture)
        {
            if (material == null)
                return;

            if (material.HasProperty("_BaseColor"))
                material.SetColor("_BaseColor", Color.white);
            if (material.HasProperty("_Color"))
                material.SetColor("_Color", Color.white);
            if (material.HasProperty("_Metallic"))
                material.SetFloat("_Metallic", 0f);
            if (material.HasProperty("_Smoothness"))
                material.SetFloat("_Smoothness", 0f);

            SetAlbedo(material, texture);
            ApplyCutout(material, BuildingAssetImporter.DefaultAlphaRef);
            ApplyTwoSided(material, twoSided);
        }

        internal static void SetAlbedo(Material material, Texture texture)
        {
            if (material == null || texture == null)
                return;
            foreach (var property in AlbedoProperties)
            {
                if (material.HasProperty(property))
                    material.SetTexture(property, texture);
            }
        }

        internal static Texture2D PipelineAlbedo(this Material material) => Albedo(material);

        internal static Texture2D Albedo(Material material)
        {
            if (material == null)
                return null;
            foreach (var property in AlbedoProperties)
            {
                if (!material.HasProperty(property))
                    continue;
                if (material.GetTexture(property) is Texture2D texture)
                    return texture;
            }

            return null;
        }

        internal static bool IsTwoSided(Material material)
        {
            if (material == null)
                return false;
            if (material.HasProperty("_DoubleSidedEnable") && material.GetFloat("_DoubleSidedEnable") > 0.5f)
                return true;
            return material.HasProperty("_Cull") &&
                Mathf.Approximately(material.GetFloat("_Cull"), (float)CullMode.Off);
        }

        internal static bool UsesAngelicaLitModel(Material material)
        {
            var name = material != null && material.shader != null ? material.shader.name : string.Empty;
            return name.IndexOf("Angelica LitModel", StringComparison.Ordinal) >= 0;
        }

        private static void ApplyCutout(Material material, float cutoff)
        {
            if (material.HasProperty("_AlphaClip"))
                material.SetFloat("_AlphaClip", 1f);
            if (material.HasProperty("_Cutoff"))
                material.SetFloat("_Cutoff", cutoff);
            if (material.HasProperty("_AlphaCutoffEnable"))
                material.SetFloat("_AlphaCutoffEnable", 1f);
            if (material.HasProperty("_AlphaCutoff"))
                material.SetFloat("_AlphaCutoff", cutoff);
            material.EnableKeyword("_ALPHATEST_ON");
            material.SetOverrideTag("RenderType", "TransparentCutout");
            material.renderQueue = (int)RenderQueue.AlphaTest;
        }

        private static void ApplyTwoSided(Material material, bool twoSided)
        {
            if (material.HasProperty("_Cull"))
                material.SetFloat("_Cull", twoSided ? (float)CullMode.Off : (float)CullMode.Back);
            if (material.HasProperty("_CullMode"))
                material.SetFloat("_CullMode", twoSided ? 0f : 2f);
            if (material.HasProperty("_DoubleSidedEnable"))
                material.SetFloat("_DoubleSidedEnable", twoSided ? 1f : 0f);
            if (twoSided)
                material.EnableKeyword("_DOUBLESIDED_ON");
            else
                material.DisableKeyword("_DOUBLESIDED_ON");
        }
    }
}
