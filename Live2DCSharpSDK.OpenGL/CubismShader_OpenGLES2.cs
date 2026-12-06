// SPDX-License-Identifier: MIT
// Copyright (c) 2024 Coloryr
// Copyright (c) 2026 Shasnow

using Live2DCSharpSDK.Framework;
using Live2DCSharpSDK.Framework.Core;
using Live2DCSharpSDK.Framework.Model;
using Live2DCSharpSDK.Framework.Rendering;
using Live2DCSharpSDK.Framework.Type;

namespace Live2DCSharpSDK.OpenGL;

/// <summary>
/// Cubism 5 対応の OpenGL ES2 シェーダ管理。
/// 旧バージョンのシェーダに加えて、5.3 以降のブレンドモード / オフスクリーン用シェーダを提供する。
/// </summary>
internal class CubismShader_OpenGLES2(OpenGLApi gl)
{
    private const string GLES2 = "#version 100\n";
    private const string GLES2C = GLES2 + "precision highp float;\n";

    //------------------------------------------------------------------
    // シェーダソース（Live2D Cubism SDK for Native 5-r.5 / StandardES）
    //------------------------------------------------------------------

    private const string VertShaderSrcCopy = GLES2 + @"
attribute vec4 a_position;
attribute vec2 a_texCoord;
varying vec2 v_texCoord;
void main()
{
    v_texCoord = a_texCoord;
    gl_Position = a_position;
}";

    private const string FragShaderSrcCopy = GLES2C + @"
varying vec2 v_texCoord;
uniform sampler2D s_texture0;
uniform vec4 u_baseColor;
void main()
{
    gl_FragColor = texture2D(s_texture0, v_texCoord) * u_baseColor;
}";

    private const string VertShaderSrcSetupMask = GLES2 + @"
attribute vec4 a_position;
attribute vec2 a_texCoord;
varying vec2 v_texCoord;
varying vec4 v_myPos;
uniform mat4 u_clipMatrix;
void main()
{
    gl_Position = u_clipMatrix * a_position;
    v_myPos = u_clipMatrix * a_position;
    v_texCoord = a_texCoord;
    v_texCoord.y = 1.0 - v_texCoord.y;
}";

    private const string FragShaderSrcSetupMask = GLES2C + @"
varying vec2 v_texCoord;
varying vec4 v_myPos;
uniform sampler2D s_texture0;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
void main()
{
    float isInside =
        step(u_baseColor.x, v_myPos.x/v_myPos.w)
        * step(u_baseColor.y, v_myPos.y/v_myPos.w)
        * step(v_myPos.x/v_myPos.w, u_baseColor.z)
        * step(v_myPos.y/v_myPos.w, u_baseColor.w);
    gl_FragColor = u_channelFlag * texture2D(s_texture0, v_texCoord).a * isInside;
}";

    private const string VertShaderSrc = GLES2 + @"
attribute vec4 a_position;
attribute vec2 a_texCoord;
varying vec2 v_texCoord;
uniform mat4 u_matrix;
void main()
{
    gl_Position = u_matrix * a_position;
    v_texCoord = a_texCoord;
    v_texCoord.y = 1.0 - v_texCoord.y;
}";

    private const string VertShaderSrcMasked = GLES2 + @"
attribute vec4 a_position;
attribute vec2 a_texCoord;
varying vec2 v_texCoord;
varying vec4 v_clipPos;
uniform mat4 u_matrix;
uniform mat4 u_clipMatrix;
void main()
{
    gl_Position = u_matrix * a_position;
    v_clipPos = u_clipMatrix * a_position;
    v_texCoord = a_texCoord;
    v_texCoord.y = 1.0 - v_texCoord.y;
}";

    private const string VertShaderSrcBlend = GLES2 + @"
attribute vec4 a_position;
attribute vec2 a_texCoord;
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
uniform mat4 u_matrix;
void main()
{
    gl_Position = u_matrix * a_position;
    v_texCoord = a_texCoord;
    v_texCoord.y = 1.0 - v_texCoord.y;
    vec2 ndcPos = gl_Position.xy / gl_Position.w;
    v_blendCoord = ndcPos * 0.5 + 0.5;
}";

    private const string VertShaderSrcMaskedBlend = GLES2 + @"
attribute vec4 a_position;
attribute vec2 a_texCoord;
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
varying vec4 v_clipPos;
uniform mat4 u_matrix;
uniform mat4 u_clipMatrix;
void main()
{
    gl_Position = u_matrix * a_position;
    v_clipPos = u_clipMatrix * a_position;
    v_texCoord = a_texCoord;
    v_texCoord.y = 1.0 - v_texCoord.y;
    vec2 ndcPos = gl_Position.xy / gl_Position.w;
    v_blendCoord = ndcPos * 0.5 + 0.5;
}";

    private const string FragShaderSrc = GLES2C + @"
varying vec2 v_texCoord;
uniform sampler2D s_texture0;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = texColor.rgb + u_screenColor.rgb - (texColor.rgb * u_screenColor.rgb);
    vec4 color = texColor * u_baseColor;
    gl_FragColor = vec4(color.rgb * color.a, color.a);
}";

    private const string FragShaderSrcMask = GLES2C + @"
varying vec2 v_texCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = texColor.rgb + u_screenColor.rgb - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = texColor * u_baseColor;
    col_formask.rgb = col_formask.rgb  * col_formask.a;
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    col_formask = col_formask * maskVal;
    gl_FragColor = col_formask;
}";

    private const string FragShaderSrcMaskInverted = GLES2C + @"
varying vec2 v_texCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = texColor.rgb + u_screenColor.rgb - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = texColor * u_baseColor;
    col_formask.rgb = col_formask.rgb  * col_formask.a;
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    col_formask = col_formask * (1.0 - maskVal);
    gl_FragColor = col_formask;
}";

    private const string FragShaderSrcPremultipliedAlpha = GLES2C + @"
varying vec2 v_texCoord;
uniform sampler2D s_texture0;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = (texColor.rgb + u_screenColor.rgb * texColor.a) - (texColor.rgb * u_screenColor.rgb);
    gl_FragColor = texColor * u_baseColor;
}";

    private const string FragShaderSrcMaskPremultipliedAlpha = GLES2C + @"
varying vec2 v_texCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = (texColor.rgb + u_screenColor.rgb * texColor.a) - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = texColor * u_baseColor;
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    col_formask = col_formask * maskVal;
    gl_FragColor = col_formask;
}";

    private const string FragShaderSrcMaskInvertedPremultipliedAlpha = GLES2C + @"
varying vec2 v_texCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = (texColor.rgb + u_screenColor.rgb * texColor.a) - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = texColor * u_baseColor;
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    col_formask = col_formask * (1.0 - maskVal);
    gl_FragColor = col_formask;
}";

    private const string FragShaderSrcBlend = GLES2C + @"
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
uniform sampler2D s_texture0;
uniform sampler2D s_blendTexture;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
vec4 ConvertPremultipliedToStraight(vec4 source);
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination);
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination);
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = texColor.rgb + u_screenColor.rgb - (texColor.rgb * u_screenColor.rgb);
    vec4 colorSource = texColor * u_baseColor;
    vec4 colorDestination = ConvertPremultipliedToStraight(texture2D(s_blendTexture, v_blendCoord));
    gl_FragColor = AlphaBlend(ColorBlend(colorSource.rgb, colorDestination.rgb), colorSource, colorDestination);
}";

    private const string FragShaderSrcMaskBlend = GLES2C + @"
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform sampler2D s_blendTexture;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
vec4 ConvertPremultipliedToStraight(vec4 source);
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination);
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination);
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = texColor.rgb + u_screenColor.rgb - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = texColor * u_baseColor;
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    vec4 colorSource = vec4(col_formask.rgb, col_formask.a * maskVal);
    vec4 colorDestination = ConvertPremultipliedToStraight(texture2D(s_blendTexture, v_blendCoord));
    gl_FragColor = AlphaBlend(ColorBlend(colorSource.rgb, colorDestination.rgb), colorSource, colorDestination);
}";

    private const string FragShaderSrcMaskInvertedBlend = GLES2C + @"
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform sampler2D s_blendTexture;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
vec4 ConvertPremultipliedToStraight(vec4 source);
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination);
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination);
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = texColor.rgb + u_screenColor.rgb - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = texColor * u_baseColor;
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    vec4 colorSource = vec4(col_formask.rgb, col_formask.a * (1.0 - maskVal));
    vec4 colorDestination = ConvertPremultipliedToStraight(texture2D(s_blendTexture, v_blendCoord));
    gl_FragColor = AlphaBlend(ColorBlend(colorSource.rgb, colorDestination.rgb), colorSource, colorDestination);
}";

    private const string FragShaderSrcPremultipliedAlphaBlend = GLES2C + @"
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
uniform sampler2D s_texture0;
uniform sampler2D s_blendTexture;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
vec4 ConvertPremultipliedToStraight(vec4 source);
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination);
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination);
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = (texColor.rgb + u_screenColor.rgb * texColor.a) - (texColor.rgb * u_screenColor.rgb);
    vec4 colorSource = ConvertPremultipliedToStraight(texColor * u_baseColor);
    vec4 colorDestination = ConvertPremultipliedToStraight(texture2D(s_blendTexture, v_blendCoord));
    gl_FragColor = AlphaBlend(ColorBlend(colorSource.rgb, colorDestination.rgb), colorSource, colorDestination);
}";

    private const string FragShaderSrcMaskPremultipliedAlphaBlend = GLES2C + @"
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform sampler2D s_blendTexture;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
vec4 ConvertPremultipliedToStraight(vec4 source);
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination);
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination);
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = (texColor.rgb + u_screenColor.rgb * texColor.a) - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = ConvertPremultipliedToStraight(texColor * u_baseColor);
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    vec4 colorSource = vec4(col_formask.rgb, col_formask.a * maskVal);
    vec4 colorDestination = ConvertPremultipliedToStraight(texture2D(s_blendTexture, v_blendCoord));
    gl_FragColor = AlphaBlend(ColorBlend(colorSource.rgb, colorDestination.rgb), colorSource, colorDestination);
}";

    private const string FragShaderSrcMaskInvertedPremultipliedAlphaBlend = GLES2C + @"
varying vec2 v_texCoord;
varying vec2 v_blendCoord;
varying vec4 v_clipPos;
uniform sampler2D s_texture0;
uniform sampler2D s_texture1;
uniform sampler2D s_blendTexture;
uniform vec4 u_channelFlag;
uniform vec4 u_baseColor;
uniform vec4 u_multiplyColor;
uniform vec4 u_screenColor;
vec4 ConvertPremultipliedToStraight(vec4 source);
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination);
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination);
void main()
{
    vec4 texColor = texture2D(s_texture0, v_texCoord);
    texColor.rgb = texColor.rgb * u_multiplyColor.rgb;
    texColor.rgb = (texColor.rgb + u_screenColor.rgb * texColor.a) - (texColor.rgb * u_screenColor.rgb);
    vec4 col_formask = ConvertPremultipliedToStraight(texColor * u_baseColor);
    vec4 clipMask = (1.0 - texture2D(s_texture1, v_clipPos.xy / v_clipPos.w)) * u_channelFlag;
    float maskVal = clipMask.r + clipMask.g + clipMask.b + clipMask.a;
    vec4 colorSource = vec4(col_formask.rgb, col_formask.a * (1.0 - maskVal));
    vec4 colorDestination = ConvertPremultipliedToStraight(texture2D(s_blendTexture, v_blendCoord));
    gl_FragColor = AlphaBlend(ColorBlend(colorSource.rgb, colorDestination.rgb), colorSource, colorDestination);
}";

    private const string FragShaderSrcColorBlend = @"
vec4 ConvertPremultipliedToStraight(vec4 source)
{
    if (abs(source.a) < 0.00001)
    {
        source.rgb = vec3(0.0, 0.0, 0.0);
    }
    else
    {
        source.rgb /= source.a;
    }
    return source;
}

#if !defined CSM_COLOR_BLEND_MODE
#error not define symbol: CSM_COLOR_BLEND_MODE.
#elif CSM_COLOR_BLEND_MODE == 0
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return colorSource;
}
#elif CSM_COLOR_BLEND_MODE == 1
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return min(colorSource + colorDestination, 1.0);
}
#elif CSM_COLOR_BLEND_MODE == 2
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return colorSource + colorDestination;
}
#elif CSM_COLOR_BLEND_MODE == 3
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return min(colorSource, colorDestination);
}
#elif CSM_COLOR_BLEND_MODE == 4
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return colorSource * colorDestination;
}
#elif CSM_COLOR_BLEND_MODE == 5
float ColorBurn(float colorSource, float colorDestination)
{
    if (abs(colorDestination - 1.0) < 0.000001)
    {
        return 1.0;
    }
    else if (abs(colorSource) < 0.000001)
    {
        return 0.0;
    }
    return 1.0 - min(1.0, (1.0 - colorDestination) / colorSource);
}
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return vec3(
        ColorBurn(colorSource.r, colorDestination.r),
        ColorBurn(colorSource.g, colorDestination.g),
        ColorBurn(colorSource.b, colorDestination.b)
    );
}
#elif CSM_COLOR_BLEND_MODE == 6
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return max(vec3(0.0), colorSource + colorDestination - 1.0);
}
#elif CSM_COLOR_BLEND_MODE == 7
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return max(colorSource, colorDestination);
}
#elif CSM_COLOR_BLEND_MODE == 8
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return colorSource + colorDestination - colorSource * colorDestination;
}
#elif CSM_COLOR_BLEND_MODE == 9
float ColorDodge(float colorSource, float colorDestination)
{
    if (colorDestination <= 0.0)
    {
        return 0.0;
    }
    else if (colorSource == 1.0)
    {
        return 1.0;
    }
    return min(1.0, colorDestination / (1.0 - colorSource));
}
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return vec3(
        ColorDodge(colorSource.r, colorDestination.r),
        ColorDodge(colorSource.g, colorDestination.g),
        ColorDodge(colorSource.b, colorDestination.b)
    );
}
#elif CSM_COLOR_BLEND_MODE == 10
float Overlay(float colorSource, float colorDestination)
{
    float mul = 2.0 * colorSource * colorDestination;
    float scr = 1.0 - 2.0 * (1.0 - colorSource) * (1.0 - colorDestination);
    return colorDestination < 0.5 ? mul : scr;
}
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return vec3(
        Overlay(colorSource.r, colorDestination.r),
        Overlay(colorSource.g, colorDestination.g),
        Overlay(colorSource.b, colorDestination.b)
    );
}
#elif CSM_COLOR_BLEND_MODE == 11
float SoftLight(float colorSource, float colorDestination)
{
    float val1 = colorDestination - (1.0 - 2.0 * colorSource) * colorDestination * (1.0 - colorDestination);
    float val2 = colorDestination + (2.0 * colorSource - 1.0) * colorDestination * ((16.0 * colorDestination - 12.0) * colorDestination + 3.0);
    float val3 = colorDestination + (2.0 * colorSource - 1.0) * (sqrt(colorDestination) - colorDestination);
    if (colorSource <= 0.5)
    {
        return val1;
    }
    else if (colorDestination <= 0.25)
    {
        return val2;
    }
    return val3;
}
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return vec3(
        SoftLight(colorSource.r, colorDestination.r),
        SoftLight(colorSource.g, colorDestination.g),
        SoftLight(colorSource.b, colorDestination.b)
    );
}
#elif CSM_COLOR_BLEND_MODE == 12
float HardLight(float colorSource, float colorDestination)
{
    float mul = 2.0 * colorSource * colorDestination;
    float scr = 1.0 - 2.0 * (1.0 - colorSource) * (1.0 - colorDestination);
    if (colorSource < 0.5)
    {
        return mul;
    }
    return scr;
}
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return vec3(
        HardLight(colorSource.r, colorDestination.r),
        HardLight(colorSource.g, colorDestination.g),
        HardLight(colorSource.b, colorDestination.b)
    );
}
#elif CSM_COLOR_BLEND_MODE == 13
float LinearLight(float colorSource, float colorDestination)
{
    float burn = max(0.0, 2.0 * colorSource + colorDestination - 1.0);
    float dodge = min(1.0, 2.0 * (colorSource - 0.5) + colorDestination);
    if (colorSource < 0.5)
    {
        return burn;
    }
    return dodge;
}
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return vec3(
        LinearLight(colorSource.r, colorDestination.r),
        LinearLight(colorSource.g, colorDestination.g),
        LinearLight(colorSource.b, colorDestination.b)
    );
}
#elif CSM_COLOR_BLEND_MODE == 14 || CSM_COLOR_BLEND_MODE == 15
const float rCoeff = 0.30;
const float gCoeff = 0.59;
const float bCoeff = 0.11;
float GetMax(vec3 rgbC)
{
    return max(rgbC.r, max(rgbC.g, rgbC.b));
}
float GetMin(vec3 rgbC)
{
    return min(rgbC.r, min(rgbC.g, rgbC.b));
}
float GetRange(vec3 rgbC)
{
    return max(rgbC.r, max(rgbC.g, rgbC.b)) - min(rgbC.r, min(rgbC.g, rgbC.b));
}
float Saturation(vec3 rgbC)
{
    return GetRange(rgbC);
}
float Luma(vec3 rgbC)
{
    return rCoeff * rgbC.r + gCoeff * rgbC.g + bCoeff * rgbC.b;
}
vec3 ClipColor(vec3 rgbC)
{
    float luma = Luma(rgbC);
    float maxv = GetMax(rgbC);
    float minv = GetMin(rgbC);
    vec3 outputColor = rgbC;
    outputColor = minv < 0.0 ? luma + (outputColor - luma) * luma / (luma - minv) : outputColor;
    outputColor = maxv > 1.0 ? luma + (outputColor - luma) * (1.0 - luma) / (maxv - luma) : outputColor;
    return outputColor;
}
vec3 SetLuma(vec3 rgbC, float luma)
{
    return ClipColor(rgbC + (luma - Luma(rgbC)));
}
vec3 SetSaturation(vec3 rgbC, float saturation)
{
    float maxv = GetMax(rgbC);
    float minv = GetMin(rgbC);
    float medv = rgbC.r + rgbC.g + rgbC.b - maxv - minv;
    float outputMax, outputMed, outputMin;
    outputMax = minv < maxv ? saturation : 0.0;
    outputMed = minv < maxv ? (medv - minv) * saturation / (maxv - minv) : 0.0;
    outputMin = 0.0;
    if (rgbC.r == maxv)
    {
        return rgbC.b < rgbC.g ? vec3(outputMax, outputMed, outputMin) : vec3(outputMax, outputMin, outputMed);
    }
    else if (rgbC.g == maxv)
    {
        return rgbC.r < rgbC.b ? vec3(outputMin, outputMax, outputMed) : vec3(outputMed, outputMax, outputMin);
    }
    else
    {
        return rgbC.g < rgbC.r ? vec3(outputMed, outputMin, outputMax) : vec3(outputMin, outputMed, outputMax);
    }
}
#if CSM_COLOR_BLEND_MODE == 14
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return SetLuma(SetSaturation(colorSource, Saturation(colorDestination)), Luma(colorDestination));
}
#elif CSM_COLOR_BLEND_MODE == 15
vec3 ColorBlend(vec3 colorSource, vec3 colorDestination)
{
    return SetLuma(colorSource, Luma(colorDestination));
}
#endif
#else
#error not supported blend function.
#endif
";

    private const string FragShaderSrcAlphaBlend = @"
#if !defined CSM_ALPHA_BLEND_MODE
#error not define symbol: CSM_ALPHA_BLEND_MODE.
#else
vec4 OverlapRgba(vec3 color, vec3 colorSource, vec3 colorDestination, vec3 parameter)
{
    vec3 rgb = color * parameter.x + colorSource * parameter.y + colorDestination * parameter.z;
    float alpha = parameter.x + parameter.y + parameter.z;
    return vec4(rgb, alpha);
}
#if CSM_ALPHA_BLEND_MODE == 0
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination)
{
    vec3 parameter = vec3(colorSource.a * colorDestination.a, colorSource.a * (1.0 - colorDestination.a), colorDestination.a * (1.0 - colorSource.a));
    return OverlapRgba(color, colorSource.rgb, colorDestination.rgb, parameter);
}
#elif CSM_ALPHA_BLEND_MODE == 1
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination)
{
    vec3 parameter = vec3(colorSource.a * colorDestination.a, 0, colorDestination.a * (1.0 - colorSource.a));
    return OverlapRgba(color, colorSource.rgb, colorDestination.rgb, parameter);
}
#elif CSM_ALPHA_BLEND_MODE == 2
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination)
{
    vec3 parameter = vec3(0.0, 0.0, colorDestination.a * (1.0 - colorSource.a));
    return OverlapRgba(color, colorSource.rgb, colorDestination.rgb, parameter);
}
#elif CSM_ALPHA_BLEND_MODE == 3
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination)
{
    vec3 parameter = vec3(min(colorSource.a, colorDestination.a), max(colorSource.a - colorDestination.a, 0.0), max(colorDestination.a - colorSource.a, 0.0));
    return OverlapRgba(color, colorSource.rgb, colorDestination.rgb, parameter);
}
#elif CSM_ALPHA_BLEND_MODE == 4
vec4 AlphaBlend(vec3 color, vec4 colorSource, vec4 colorDestination)
{
    vec3 parameter = vec3(max(colorSource.a + colorDestination.a - 1.0, 0.0), min(colorSource.a, 1.0 - colorDestination.a), min(colorDestination.a, 1.0 - colorSource.a));
    return OverlapRgba(color, colorSource.rgb, colorDestination.rgb, parameter);
}
#else
#error not supported blend function
#endif
#endif
";

    //------------------------------------------------------------------
    // シェーダセット
    //------------------------------------------------------------------

    /// <summary>
    /// 旧来（5.2 以前）のシェーダセット。添字はマスク種別。
    /// 0: なし, 1: マスク, 2: マスク反転, 3: PMA なし, 4: PMA マスク, 5: PMA マスク反転
    /// </summary>
    private readonly CubismShaderSet[] _legacySets = new CubismShaderSet[6];

    /// <summary>
    /// 5.3 以降のブレンドモード用シェーダセット（遅延生成）。
    /// キー: colorMode(0..15) * 1000 + alphaType(0..4) * 10 + maskType(0..5)
    /// </summary>
    private readonly Dictionary<int, CubismShaderSet> _blendSets = [];

    internal CubismShaderSet CopyShader { get; private set; } = new();
    internal CubismShaderSet SetupMaskShader { get; private set; } = new();

    private bool _initialized;

    internal bool s_extMode;
    internal bool s_extPAMode;

    internal void SetExtShaderMode(bool extMode, bool extPAMode)
    {
        s_extMode = extMode;
        s_extPAMode = extPAMode;
    }

    internal void ReleaseShaderProgram()
    {
        foreach (var set in _legacySets)
        {
            if (set != null && set.ShaderProgram != 0)
            {
                gl.DeleteProgram(set.ShaderProgram);
            }
        }
        foreach (var set in _blendSets.Values)
        {
            if (set.ShaderProgram != 0)
            {
                gl.DeleteProgram(set.ShaderProgram);
            }
        }
        if (CopyShader.ShaderProgram != 0)
        {
            gl.DeleteProgram(CopyShader.ShaderProgram);
        }
        if (SetupMaskShader.ShaderProgram != 0)
        {
            gl.DeleteProgram(SetupMaskShader.ShaderProgram);
        }
        _blendSets.Clear();
        _initialized = false;
    }

    internal void GenerateShaders()
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        CopyShader = new CubismShaderSet();
        CopyShader.ShaderProgram = LoadShaderProgram(VertShaderSrcCopy, FragShaderSrcCopy);
        SetShaderSet(CopyShader, MaskType.None);

        SetupMaskShader = new CubismShaderSet();
        SetupMaskShader.ShaderProgram = LoadShaderProgram(VertShaderSrcSetupMask, FragShaderSrcSetupMask);
        SetShaderSet(SetupMaskShader, MaskType.None);

        // マスク生成用シェーダは u_clipMatrix / u_channelFlag も使用する
        SetupMaskShader.UniformClipMatrixLocation = gl.GetUniformLocation(SetupMaskShader.ShaderProgram, "u_clipMatrix");
        SetupMaskShader.UnifromChannelFlagLocation = gl.GetUniformLocation(SetupMaskShader.ShaderProgram, "u_channelFlag");

        string[] verts =
        [
            VertShaderSrc, VertShaderSrcMasked, VertShaderSrcMasked,
            VertShaderSrc, VertShaderSrcMasked, VertShaderSrcMasked
        ];
        string[] frags =
        [
            FragShaderSrc, FragShaderSrcMask, FragShaderSrcMaskInverted,
            FragShaderSrcPremultipliedAlpha, FragShaderSrcMaskPremultipliedAlpha, FragShaderSrcMaskInvertedPremultipliedAlpha
        ];
        for (int maskType = 0; maskType < 6; ++maskType)
        {
            var set = new CubismShaderSet();
            set.ShaderProgram = LoadShaderProgram(verts[maskType], frags[maskType]);
            SetShaderSet(set, (MaskType)maskType);
            _legacySets[maskType] = set;
        }
    }

    private enum MaskType
    {
        None = 0,
        Masked = 1,
        MaskedInverted = 2,
        PremultipliedAlpha = 3,
        MaskedPremultipliedAlpha = 4,
        MaskedInvertedPremultipliedAlpha = 5
    }

    private void SetShaderSet(CubismShaderSet shaderSets, MaskType maskType, bool isBlendMode = false)
    {
        shaderSets.AttributePositionLocation = gl.GetAttribLocation(shaderSets.ShaderProgram, "a_position");
        shaderSets.AttributeTexCoordLocation = gl.GetAttribLocation(shaderSets.ShaderProgram, "a_texCoord");
        shaderSets.SamplerTexture0Location = gl.GetUniformLocation(shaderSets.ShaderProgram, "s_texture0");
        if (isBlendMode)
        {
            shaderSets.SamplerBlendTextureLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "s_blendTexture");
        }
        shaderSets.UniformMatrixLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "u_matrix");
        shaderSets.UniformBaseColorLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "u_baseColor");
        shaderSets.UniformMultiplyColorLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "u_multiplyColor");
        shaderSets.UniformScreenColorLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "u_screenColor");

        switch (maskType)
        {
            case MaskType.Masked:
            case MaskType.MaskedInverted:
            case MaskType.MaskedPremultipliedAlpha:
            case MaskType.MaskedInvertedPremultipliedAlpha:
                shaderSets.SamplerTexture1Location = gl.GetUniformLocation(shaderSets.ShaderProgram, "s_texture1");
                shaderSets.UniformClipMatrixLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "u_clipMatrix");
                shaderSets.UnifromChannelFlagLocation = gl.GetUniformLocation(shaderSets.ShaderProgram, "u_channelFlag");
                break;
        }
    }

    /// <summary>
    /// Core のカラーブレンドタイプをシェーダのカラーブレンドモード(0..15)へ変換する。
    /// </summary>
    private static int GetColorBlendModeIndex(int colorBlendType)
    {
        return colorBlendType switch
        {
            CsmEnum.CsmColorBlendType_Normal => 0,
            CsmEnum.CsmColorBlendType_AddCompatible => 1,
            CsmEnum.CsmColorBlendType_MultiplyCompatible => 4,
            CsmEnum.CsmColorBlendType_Add => 1,
            CsmEnum.CsmColorBlendType_AddGlow => 2,
            CsmEnum.CsmColorBlendType_Darken => 3,
            CsmEnum.CsmColorBlendType_Multiply => 4,
            CsmEnum.CsmColorBlendType_ColorBurn => 5,
            CsmEnum.CsmColorBlendType_LinearBurn => 6,
            CsmEnum.CsmColorBlendType_Lighten => 7,
            CsmEnum.CsmColorBlendType_Screen => 8,
            CsmEnum.CsmColorBlendType_ColorDodge => 9,
            CsmEnum.CsmColorBlendType_Overlay => 10,
            CsmEnum.CsmColorBlendType_SoftLight => 11,
            CsmEnum.CsmColorBlendType_HardLight => 12,
            CsmEnum.CsmColorBlendType_LinearLight => 13,
            CsmEnum.CsmColorBlendType_Hue => 14,
            CsmEnum.CsmColorBlendType_Color => 15,
            _ => 0
        };
    }

    /// <summary>
    /// 旧来のシェーダを使うか（AddCompatible / MultiplyCompatible / Normal Over）を判定する。
    /// </summary>
    private static bool IsLegacyBlendMode(CsmBlendMode blendMode)
    {
        // AddCompatible / MultiplyCompatible はアルファ種別に関係なく旧来のブレンドを使用する
        if (blendMode.ColorBlendType is
            CsmEnum.CsmColorBlendType_AddCompatible or
            CsmEnum.CsmColorBlendType_MultiplyCompatible)
        {
            return true;
        }

        return blendMode.ColorBlendType == CsmEnum.CsmColorBlendType_Normal
            && blendMode.AlphaBlendType == CsmEnum.CsmAlphaBlendType_Over;
    }

    private CubismShaderSet GetLegacySet(CsmBlendMode blendMode, int maskType)
    {
        if (blendMode.ColorBlendType == CsmEnum.CsmColorBlendType_AddCompatible)
        {
            // 加算は通常シェーダ + BlendFunc で表現
            return _legacySets[maskType];
        }
        return _legacySets[maskType];
    }

    private CubismShaderSet GetBlendSet(CsmBlendMode blendMode, int maskType)
    {
        int colorMode = GetColorBlendModeIndex(blendMode.ColorBlendType);
        int alphaMode = blendMode.AlphaBlendType;
        int key = colorMode * 1000 + alphaMode * 10 + maskType;
        if (_blendSets.TryGetValue(key, out var set))
        {
            return set;
        }

        string vert = maskType is 0 or 3 ? VertShaderSrcBlend : VertShaderSrcMaskedBlend;
        string frag = maskType switch
        {
            0 => FragShaderSrcBlend,
            1 => FragShaderSrcMaskBlend,
            2 => FragShaderSrcMaskInvertedBlend,
            3 => FragShaderSrcPremultipliedAlphaBlend,
            4 => FragShaderSrcMaskPremultipliedAlphaBlend,
            _ => FragShaderSrcMaskInvertedPremultipliedAlphaBlend
        };

        string fullFrag = frag
            + "\n#define CSM_COLOR_BLEND_MODE " + colorMode + "\n"
            + FragShaderSrcColorBlend
            + "\n#define CSM_ALPHA_BLEND_MODE " + alphaMode + "\n"
            + FragShaderSrcAlphaBlend;

        set = new CubismShaderSet();
        set.ShaderProgram = LoadShaderProgram(vert, fullFrag);
        SetShaderSet(set, (MaskType)maskType, true);
        _blendSets[key] = set;
        return set;
    }

    //------------------------------------------------------------------
    // シェーダセットアップ
    //------------------------------------------------------------------

    internal unsafe void SetupShaderProgramForDrawable(CubismRenderer_OpenGLES2 renderer, CubismModel model, int index)
    {
        GenerateShaders();

        bool masked = renderer.ClippingContextBufferForDrawable != null;
        bool invertedMask = model.GetDrawableInvertedMask(index);
        bool isPremultipliedAlpha = renderer.IsPremultipliedAlpha;
        int maskType = (masked ? (invertedMask ? 2 : 1) : 0) + (isPremultipliedAlpha ? 3 : 0);

        CsmBlendMode blendMode = model.GetDrawableBlendModeType(index);
        int SRC_COLOR;
        int DST_COLOR;
        int SRC_ALPHA;
        int DST_ALPHA;
        CubismShaderSet shaderSet;
        bool isBlendMode = false;
        int blendTexture = 0;

        if (!IsLegacyBlendMode(blendMode))
        {
            // 5.3 以降
            shaderSet = GetBlendSet(blendMode, maskType);
            isBlendMode = true;
            SRC_COLOR = gl.GL_ONE;
            DST_COLOR = gl.GL_ZERO;
            SRC_ALPHA = gl.GL_ONE;
            DST_ALPHA = gl.GL_ZERO;

            var source = renderer.CurrentOffscreen != null
                ? renderer.CopyRenderTarget(renderer.CurrentOffscreen.RenderTarget)
                : renderer.CopyOffscreenRenderTarget();
            blendTexture = source.ColorBuffer;
        }
        else
        {
            shaderSet = GetLegacySet(blendMode, maskType);
            switch (blendMode.ColorBlendType)
            {
                case CsmEnum.CsmColorBlendType_AddCompatible:
                    SRC_COLOR = gl.GL_ONE;
                    DST_COLOR = gl.GL_ONE;
                    SRC_ALPHA = gl.GL_ZERO;
                    DST_ALPHA = gl.GL_ONE;
                    break;
                case CsmEnum.CsmColorBlendType_MultiplyCompatible:
                    SRC_COLOR = gl.GL_DST_COLOR;
                    DST_COLOR = gl.GL_ONE_MINUS_SRC_ALPHA;
                    SRC_ALPHA = gl.GL_ZERO;
                    DST_ALPHA = gl.GL_ONE;
                    break;
                default:
                    SRC_COLOR = gl.GL_ONE;
                    DST_COLOR = gl.GL_ONE_MINUS_SRC_ALPHA;
                    SRC_ALPHA = gl.GL_ONE;
                    DST_ALPHA = gl.GL_ONE_MINUS_SRC_ALPHA;
                    break;
            }
        }

        gl.UseProgram(shaderSet.ShaderProgram);

        SetupTexture(renderer, model, index, shaderSet);
        SetVertexAttributes(renderer, index, shaderSet);

        if (masked)
        {
            gl.ActiveTexture(gl.GL_TEXTURE1);
            var draw = renderer.ClippingContextBufferForDrawable!;
            int tex = renderer.GetDrawableMaskBuffer(draw.BufferIndex).ColorBuffer;
            gl.BindTexture(gl.GL_TEXTURE_2D, tex);
            gl.Uniform1i(shaderSet.SamplerTexture1Location, 1);
            gl.UniformMatrix4fv(shaderSet.UniformClipMatrixLocation, 1, false, draw.MatrixForDraw.Tr);
            SetColorChannelUniformVariables(shaderSet, draw);
        }

        if (isBlendMode)
        {
            gl.ActiveTexture(gl.GL_TEXTURE2);
            gl.BindTexture(gl.GL_TEXTURE_2D, blendTexture);
            gl.Uniform1i(shaderSet.SamplerBlendTextureLocation, 2);
        }

        gl.UniformMatrix4fv(shaderSet.UniformMatrixLocation, 1, false, renderer.GetMvpMatrix().Tr);

        CubismTextureColor baseColor;
        if (model.IsBlendModeEnabled())
        {
            float opacity = model.GetDrawableOpacity(index);
            baseColor = new CubismTextureColor();
            baseColor.A = opacity;
            if (isPremultipliedAlpha)
            {
                baseColor.R = opacity;
                baseColor.G = opacity;
                baseColor.B = opacity;
            }
        }
        else
        {
            baseColor = renderer.GetModelColorWithOpacity(model.GetDrawableOpacity(index));
        }

        SetColorUniformVariables(shaderSet, baseColor, model.GetMultiplyColor(index), model.GetScreenColor(index));

        gl.BlendFuncSeparate(SRC_COLOR, DST_COLOR, SRC_ALPHA, DST_ALPHA);
    }

    internal unsafe void SetupShaderProgramForMask(CubismRenderer_OpenGLES2 renderer, CubismModel model, int index)
    {
        GenerateShaders();

        int SRC_COLOR = gl.GL_ZERO;
        int DST_COLOR = gl.GL_ONE_MINUS_SRC_COLOR;
        int SRC_ALPHA = gl.GL_ZERO;
        int DST_ALPHA = gl.GL_ONE_MINUS_SRC_ALPHA;

        CubismShaderSet shaderSet = SetupMaskShader;
        gl.UseProgram(shaderSet.ShaderProgram);

        var draw = renderer.ClippingContextBufferForMask!;

        SetupTexture(renderer, model, index, shaderSet);
        SetVertexAttributes(renderer, index, shaderSet);
        SetColorChannelUniformVariables(shaderSet, draw);

        gl.UniformMatrix4fv(shaderSet.UniformClipMatrixLocation, 1, false, draw.MatrixForMask.Tr);

        RectF rect = draw.LayoutBounds;
        CubismTextureColor baseColor = new(rect.X * 2.0f - 1.0f, rect.Y * 2.0f - 1.0f, rect.GetRight() * 2.0f - 1.0f, rect.GetBottom() * 2.0f - 1.0f);
        SetColorUniformVariables(shaderSet, baseColor, model.GetMultiplyColor(index), model.GetScreenColor(index));

        gl.BlendFuncSeparate(SRC_COLOR, DST_COLOR, SRC_ALPHA, DST_ALPHA);
    }

    internal unsafe void SetupShaderProgramForOffscreen(CubismRenderer_OpenGLES2 renderer, CubismModel model, CubismOffscreenRenderTarget_OpenGLES2 offscreen)
    {
        GenerateShaders();

        int offscreenIndex = offscreen.OffscreenIndex;
        bool masked = renderer.ClippingContextBufferForOffscreen != null;
        bool invertedMask = model.GetOffscreenInvertedMask(offscreenIndex);
        // オフスクリーンは PremultipliedAlpha を利用する
        int maskType = (masked ? (invertedMask ? 2 : 1) : 0) + 3;

        CsmBlendMode blendMode = model.GetOffscreenBlendModeType(offscreenIndex);
        int SRC_COLOR;
        int DST_COLOR;
        int SRC_ALPHA;
        int DST_ALPHA;
        CubismShaderSet shaderSet;
        bool isBlendMode = false;
        int blendTexture = 0;

        if (!IsLegacyBlendMode(blendMode))
        {
            shaderSet = GetBlendSet(blendMode, maskType);
            isBlendMode = true;
            SRC_COLOR = gl.GL_ONE;
            DST_COLOR = gl.GL_ZERO;
            SRC_ALPHA = gl.GL_ONE;
            DST_ALPHA = gl.GL_ZERO;

            var source = offscreen.OldOffscreen != null
                ? renderer.CopyRenderTarget(offscreen.OldOffscreen.RenderTarget)
                : renderer.CopyOffscreenRenderTarget();
            blendTexture = source.ColorBuffer;
        }
        else
        {
            shaderSet = GetLegacySet(blendMode, maskType);
            switch (blendMode.ColorBlendType)
            {
                case CsmEnum.CsmColorBlendType_AddCompatible:
                    SRC_COLOR = gl.GL_ONE;
                    DST_COLOR = gl.GL_ONE;
                    SRC_ALPHA = gl.GL_ZERO;
                    DST_ALPHA = gl.GL_ONE;
                    break;
                case CsmEnum.CsmColorBlendType_MultiplyCompatible:
                    SRC_COLOR = gl.GL_DST_COLOR;
                    DST_COLOR = gl.GL_ONE_MINUS_SRC_ALPHA;
                    SRC_ALPHA = gl.GL_ZERO;
                    DST_ALPHA = gl.GL_ONE;
                    break;
                default:
                    SRC_COLOR = gl.GL_ONE;
                    DST_COLOR = gl.GL_ONE_MINUS_SRC_ALPHA;
                    SRC_ALPHA = gl.GL_ONE;
                    DST_ALPHA = gl.GL_ONE_MINUS_SRC_ALPHA;
                    break;
            }
        }

        gl.UseProgram(shaderSet.ShaderProgram);

        // オフスクリーンのテクスチャ設定
        gl.ActiveTexture(gl.GL_TEXTURE0);
        gl.BindTexture(gl.GL_TEXTURE_2D, offscreen.RenderTarget.ColorBuffer);
        gl.Uniform1i(shaderSet.SamplerTexture0Location, 0);

        renderer.BindQuadAttributes(shaderSet, reverseUv: true);

        if (masked)
        {
            gl.ActiveTexture(gl.GL_TEXTURE1);
            var off = renderer.ClippingContextBufferForOffscreen!;
            int tex = renderer.GetOffscreenMaskBuffer(off.BufferIndex).ColorBuffer;
            gl.BindTexture(gl.GL_TEXTURE_2D, tex);
            gl.Uniform1i(shaderSet.SamplerTexture1Location, 1);
            gl.UniformMatrix4fv(shaderSet.UniformClipMatrixLocation, 1, false, off.MatrixForDraw.Tr);
            SetColorChannelUniformVariables(shaderSet, off);
        }

        if (isBlendMode)
        {
            gl.ActiveTexture(gl.GL_TEXTURE2);
            gl.BindTexture(gl.GL_TEXTURE_2D, blendTexture);
            gl.Uniform1i(shaderSet.SamplerBlendTextureLocation, 2);
        }

        // 座標変換（オフスクリーンは単位行列）
        var mvpMatrix = new Framework.Math.CubismMatrix44();
        mvpMatrix.LoadIdentity();
        gl.UniformMatrix4fv(shaderSet.UniformMatrixLocation, 1, false, mvpMatrix.Tr);

        float opacity = model.GetOffscreenOpacity(offscreenIndex);
        CubismTextureColor baseColor = new(opacity, opacity, opacity, opacity);

        var multiply = model.GetOffscreenMultiplyColor(offscreenIndex);
        var screen = model.GetOffscreenScreenColor(offscreenIndex);
        SetColorUniformVariables(shaderSet, baseColor,
            new CubismTextureColor(multiply.X, multiply.Y, multiply.Z, multiply.W),
            new CubismTextureColor(screen.X, screen.Y, screen.Z, screen.W));

        gl.BlendFuncSeparate(SRC_COLOR, DST_COLOR, SRC_ALPHA, DST_ALPHA);
    }

    internal void SetupShaderProgramForOffscreenRenderTarget(CubismRenderer_OpenGLES2 renderer)
    {
        GenerateShaders();

        int texture = renderer.CopyOffscreenRenderTarget().ColorBuffer;
        CubismTextureColor baseColor = renderer.ModelColor;
        baseColor.R *= baseColor.A;
        baseColor.G *= baseColor.A;
        baseColor.B *= baseColor.A;
        CopyTexture(texture, gl.GL_ONE, gl.GL_ONE_MINUS_SRC_ALPHA, gl.GL_ONE, gl.GL_ONE_MINUS_SRC_ALPHA, baseColor);
    }

    internal void CopyTexture(int texture, int srcColor, int dstColor, int srcAlpha, int dstAlpha, CubismTextureColor baseColor)
    {
        GenerateShaders();

        CubismShaderSet shaderSet = CopyShader;
        gl.UseProgram(shaderSet.ShaderProgram);

        gl.ActiveTexture(gl.GL_TEXTURE0);
        gl.BindTexture(gl.GL_TEXTURE_2D, texture);
        gl.Uniform1i(shaderSet.SamplerTexture0Location, 0);

        // 位置・UV は描画側で quad バッファを設定済み
        gl.Uniform4f(shaderSet.UniformBaseColorLocation, baseColor.R, baseColor.G, baseColor.B, baseColor.A);

        gl.BlendFuncSeparate(srcColor, dstColor, srcAlpha, dstAlpha);
    }

    //------------------------------------------------------------------
    // ユーティリティ
    //------------------------------------------------------------------

    public void SetVertexAttributes(CubismRenderer_OpenGLES2 renderer, int index, CubismShaderSet shaderSet)
    {
        gl.EnableVertexAttribArray(shaderSet.AttributePositionLocation);
        gl.BindBuffer(gl.GL_ARRAY_BUFFER, renderer.GetPositionBuffer(index));
        gl.VertexAttribPointer(shaderSet.AttributePositionLocation, 2, gl.GL_FLOAT, false, 2 * sizeof(float), 0);

        gl.EnableVertexAttribArray(shaderSet.AttributeTexCoordLocation);
        gl.BindBuffer(gl.GL_ARRAY_BUFFER, renderer.GetUvBuffer(index));
        gl.VertexAttribPointer(shaderSet.AttributeTexCoordLocation, 2, gl.GL_FLOAT, false, 2 * sizeof(float), 0);
    }

    public void SetupTexture(CubismRenderer_OpenGLES2 renderer, CubismModel model, int index, CubismShaderSet shaderSet)
    {
        int textureIndex = model.GetDrawableTextureIndex(index);
        int textureId = renderer.GetBindedTextureId(textureIndex);
        gl.ActiveTexture(gl.GL_TEXTURE0);
        gl.BindTexture(gl.GL_TEXTURE_2D, textureId);
        gl.Uniform1i(shaderSet.SamplerTexture0Location, 0);
    }

    public void SetColorUniformVariables(CubismShaderSet shaderSet,
        CubismTextureColor baseColor, CubismTextureColor multiplyColor, CubismTextureColor screenColor)
    {
        gl.Uniform4f(shaderSet.UniformBaseColorLocation, baseColor.R, baseColor.G, baseColor.B, baseColor.A);
        gl.Uniform4f(shaderSet.UniformMultiplyColorLocation, multiplyColor.R, multiplyColor.G, multiplyColor.B, multiplyColor.A);
        gl.Uniform4f(shaderSet.UniformScreenColorLocation, screenColor.R, screenColor.G, screenColor.B, screenColor.A);
    }

    public void SetColorChannelUniformVariables(CubismShaderSet shaderSet, CubismClippingContext contextBuffer)
    {
        int channelIndex = contextBuffer.LayoutChannelIndex;
        CubismTextureColor colorChannel = contextBuffer.Manager.GetChannelFlagAsColor(channelIndex);
        gl.Uniform4f(shaderSet.UnifromChannelFlagLocation, colorChannel.R, colorChannel.G, colorChannel.B, colorChannel.A);
    }

    internal unsafe int LoadShaderProgram(string vertShaderSrc, string fragShaderSrc)
    {
        int shaderProgram = gl.CreateProgram();

        if (!CompileShaderSource(out int vertShader, gl.GL_VERTEX_SHADER, vertShaderSrc))
        {
            CubismLog.Error("[Live2D OpenGL]Vertex shader compile error!");
            return 0;
        }

        if (!CompileShaderSource(out int fragShader, gl.GL_FRAGMENT_SHADER, fragShaderSrc))
        {
            CubismLog.Error("[Live2D OpenGL]Fragment shader compile error!");
            gl.DeleteShader(vertShader);
            gl.DeleteProgram(shaderProgram);
            return 0;
        }

        gl.AttachShader(shaderProgram, vertShader);
        gl.AttachShader(shaderProgram, fragShader);

        if (!LinkProgram(shaderProgram))
        {
            CubismLog.Error("[Live2D OpenGL]Failed to link program: %d", shaderProgram);

            if (vertShader != 0) gl.DeleteShader(vertShader);
            if (fragShader != 0) gl.DeleteShader(fragShader);
            if (shaderProgram != 0) gl.DeleteProgram(shaderProgram);

            return 0;
        }

        if (vertShader != 0)
        {
            gl.DetachShader(shaderProgram, vertShader);
            gl.DeleteShader(vertShader);
        }

        if (fragShader != 0)
        {
            gl.DetachShader(shaderProgram, fragShader);
            gl.DeleteShader(fragShader);
        }

        return shaderProgram;
    }

    internal unsafe bool CompileShaderSource(out int outShader, int shaderType, string shaderSource)
    {
        int status;

        outShader = gl.CreateShader(shaderType);
        gl.ShaderSource(outShader, shaderSource);
        gl.CompileShader(outShader);

        int logLength;
        gl.GetShaderiv(outShader, gl.GL_INFO_LOG_LENGTH, &logLength);
        if (logLength > 0)
        {
            gl.GetShaderInfoLog(outShader, out string log);
            CubismLog.Error($"[Live2D OpenGL]Shader compile log: {log}");
        }

        gl.GetShaderiv(outShader, gl.GL_COMPILE_STATUS, &status);
        if (status == gl.GL_FALSE)
        {
            gl.DeleteShader(outShader);
            return false;
        }

        return true;
    }

    internal unsafe bool LinkProgram(int shaderProgram)
    {
        int status;
        gl.LinkProgram(shaderProgram);

        int logLength;
        gl.GetProgramiv(shaderProgram, gl.GL_INFO_LOG_LENGTH, &logLength);
        if (logLength > 0)
        {
            gl.GetProgramInfoLog(shaderProgram, out string log);
            CubismLog.Error($"[Live2D OpenGL]Program link log: {log}");
        }

        gl.GetProgramiv(shaderProgram, gl.GL_LINK_STATUS, &status);
        if (status == gl.GL_FALSE)
        {
            return false;
        }

        return true;
    }

    internal unsafe bool ValidateProgram(int shaderProgram)
    {
        int logLength, status;

        gl.ValidateProgram(shaderProgram);
        gl.GetProgramiv(shaderProgram, gl.GL_INFO_LOG_LENGTH, &logLength);
        if (logLength > 0)
        {
            gl.GetProgramInfoLog(shaderProgram, out string log);
            CubismLog.Error($"[Live2D OpenGL]Validate program log: {log}");
        }

        gl.GetProgramiv(shaderProgram, gl.GL_VALIDATE_STATUS, &status);
        if (status == gl.GL_FALSE)
        {
            return false;
        }

        return true;
    }
}
