using UnityEngine;

namespace Potato;

public static class ShaderPropertyIds
{
    // Suppress beforefieldinit: UMM's main-thread Load callback triggers the first lookup.
    static ShaderPropertyIds() { }
    internal static void Initialize() { }

    // scrFloor and ADOStartup.CacheShaderPropertyIDs
    public static readonly int MainTex = Shader.PropertyToID("_MainTex");
    public static readonly int Color = Shader.PropertyToID("_Color");
    public static readonly int Alpha = Shader.PropertyToID("_Alpha");
    public static readonly int Flash = Shader.PropertyToID("_Flash");
    public static readonly int UV2Offset = Shader.PropertyToID("_UV2Offset");
    public static readonly int IconTex = Shader.PropertyToID("_IconTex");
    public static readonly int IconOutlineTex = Shader.PropertyToID("_IconOutlineTex");
    public static readonly int IconFlipped = Shader.PropertyToID("_IconFlipped");
    public static readonly int IconColor = Shader.PropertyToID("_IconColor");
    public static readonly int IconAngle = Shader.PropertyToID("_IconAngle");
    public static readonly int IconScale = Shader.PropertyToID("_IconScale");
    public static readonly int CommentColor = Shader.PropertyToID("_CommentColor");
    public static readonly int TileTex = Shader.PropertyToID("_TileTex");
    public static readonly int TileScale = Shader.PropertyToID("_TileScale");
    public static readonly int TextureRatio = Shader.PropertyToID("_TextureRatio");
    public static readonly int PerlinTex = Shader.PropertyToID("_PerlinTex");
    public static readonly int ShadowTune = Shader.PropertyToID("_ShadowTune");
    public static readonly int ShadowColor = Shader.PropertyToID("_ShadowColor");
    public static readonly int Sprite = Shader.PropertyToID("_Sprite");

    // scrHoldRenderer
    public static readonly int NumVerts = Shader.PropertyToID("_NumVerts");
    public static readonly int CCW = Shader.PropertyToID("_CCW");
    public static readonly int StartTileSize = Shader.PropertyToID("_StartTileSize");
    public static readonly int EndTileSize = Shader.PropertyToID("_EndTileSize");
    public static readonly int EntryAngle = Shader.PropertyToID("_EntryAngle");
    public static readonly int AngleLength = Shader.PropertyToID("_AngleLength");
    public static readonly int HoldWidth = Shader.PropertyToID("_HoldWidth");
    public static readonly int StartAlpha = Shader.PropertyToID("_StartAlpha");
    public static readonly int EndAlpha = Shader.PropertyToID("_EndAlpha");
    public static readonly int StartPosition = Shader.PropertyToID("_StartPosition");
    public static readonly int EndPosition = Shader.PropertyToID("_EndPosition");
    public static readonly int StartWidth = Shader.PropertyToID("_StartWidth");
    public static readonly int EndWidth = Shader.PropertyToID("_EndWidth");
    public static readonly int FillColor = Shader.PropertyToID("_FillColor");
    public static readonly int Completion = Shader.PropertyToID("_Completion");

    // scrVisualDecoration, SpriteAlphaMask and ADOStartup.CacheShaderPropertyIDs
    public static readonly int RepeatX = Shader.PropertyToID("RepeatX");
    public static readonly int RepeatY = Shader.PropertyToID("RepeatY");
    public static readonly int Opacity = Shader.PropertyToID("_Opacity");
    public static readonly int Tile = Shader.PropertyToID("_Tile");
    public static readonly int AlphaTex = Shader.PropertyToID("_AlphaTex");
    public static readonly int VisibleOutsideMask = Shader.PropertyToID("_VisibleOutsideMask");
    public static readonly int ARot = Shader.PropertyToID("_ARot");
    public static readonly int Texture1Scale = Shader.PropertyToID("_Texture1Scale");
    public static readonly int Texture1Pos = Shader.PropertyToID("_Texture1Pos");
    public static readonly int Texture1Rot = Shader.PropertyToID("_Texture1Rot");

    // PlanetSprite and VideoBloom
    public static readonly int AlphaMask = Shader.PropertyToID("_AlphaMask");
    public static readonly int PlanetTex = Shader.PropertyToID("_PlanetTex");
    public static readonly int Frame = Shader.PropertyToID("_Frame");
    public static readonly int Param0 = Shader.PropertyToID("_Param0");
    public static readonly int Param1 = Shader.PropertyToID("_Param1");
    public static readonly int Param2 = Shader.PropertyToID("_Param2");
    public static readonly int MediumBloom = Shader.PropertyToID("_MediumBloom");
    public static readonly int LargeBloom = Shader.PropertyToID("_LargeBloom");

    // CameraFilterPack
    public static readonly int BlurDirection = Shader.PropertyToID("_BlurDirection");
    public static readonly int Intensity = Shader.PropertyToID("_Intensity");
    public static readonly int Amount = Shader.PropertyToID("_Amount");
    public static readonly int GlowColor = Shader.PropertyToID("_GlowColor");
    public static readonly int Value1 = Shader.PropertyToID("_Value1");
    public static readonly int TimeX = Shader.PropertyToID("_TimeX");
    public static readonly int ScreenResolution = Shader.PropertyToID("_ScreenResolution");
    public static readonly int MainTex2 = Shader.PropertyToID("_MainTex2");
    public static readonly int Value = Shader.PropertyToID("_Value");
    public static readonly int Value2 = Shader.PropertyToID("_Value2");
    public static readonly int Value3 = Shader.PropertyToID("_Value3");
    public static readonly int Value4 = Shader.PropertyToID("_Value4");
    public static readonly int Value5 = Shader.PropertyToID("_Value5");
    public static readonly int Value6 = Shader.PropertyToID("_Value6");
    public static readonly int Value7 = Shader.PropertyToID("_Value7");
    public static readonly int Value8 = Shader.PropertyToID("_Value8");
    public static readonly int Near = Shader.PropertyToID("_Near");
    public static readonly int Far = Shader.PropertyToID("_Far");
    public static readonly int FarCamera = Shader.PropertyToID("_FarCamera");
    public static readonly int FixDistance = Shader.PropertyToID("_FixDistance");
    public static readonly int Visualize = Shader.PropertyToID("_Visualize");
    public static readonly int Speed = Shader.PropertyToID("_Speed");
    public static readonly int Fade = Shader.PropertyToID("_Fade");
    public static readonly int FadePlain = Shader.PropertyToID("Fade");
    public static readonly int LightIntensity = Shader.PropertyToID("_LightIntensity");
    public static readonly int LutTex = Shader.PropertyToID("_LutTex");
    public static readonly int Distortion = Shader.PropertyToID("_Distortion");
}
