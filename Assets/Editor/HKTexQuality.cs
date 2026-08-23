using UnityEditor;
using System;

// Texture-format experiment harness (HK_TEX). The player-level texture-compression list picks the
// FAMILY (ASTC vs DXTC); the BLOCK SIZE inside ASTC comes from the per-texture importer, which is why
// the shipped build measures ASTC 6x6 (Unity's "Compressed"/normal default) even though nothing here
// asked for 6x6. Team Cherry ships most of this art as RGBA32 — uncompressed — so 6x6 (3.56 bpp) is a
// ~9x reduction on the majority of the game's sprites. This postprocessor makes the target explicit so
// the alternatives can be measured against the originals rather than guessed at.
//
//   HK_TEX unset / "astc"  -> untouched: Unity's default (measured: ASTC 6x6, 3.56 bpp)
//   HK_TEX=astc4           -> ASTC 4x4  (8 bpp — same rate as the game's own BC7/DXT5, stronger codec
//                             than DXT at that rate, and no device-specific extension required)
//   HK_TEX=dxt             -> DXT5/BC3  (8 bpp, but needs GL_EXT_texture_compression_s3tc)
public sealed class HKTexQuality : AssetPostprocessor
{
    void OnPreprocessTexture()
    {
        string tex = (Environment.GetEnvironmentVariable("HK_TEX") ?? "").ToLowerInvariant();
        TextureImporterFormat fmt;
        if (tex == "astc4") fmt = TextureImporterFormat.ASTC_4x4;
        else if (tex == "dxt") fmt = TextureImporterFormat.DXT5;
        else return;   // baseline: leave the project's own settings alone

        var ti = (TextureImporter)assetImporter;
        var ps = ti.GetPlatformTextureSettings("Android");
        ps.overridden = true;
        ps.format = fmt;
        ti.SetPlatformTextureSettings(ps);
    }
}
