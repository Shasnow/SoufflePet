// SPDX-License-Identifier: MIT
// Copyright (c) 2024 Coloryr
// Copyright (c) 2026 Shasnow

using Live2DCSharpSDK.App;
using Live2DCSharpSDK.Framework;
using Live2DCSharpSDK.Framework.Math;
using Live2DCSharpSDK.Framework.Model;
using Live2DCSharpSDK.Framework.Rendering;

namespace Live2DCSharpSDK.OpenGL;

public class CubismRenderer_OpenGLES2 : CubismRenderer
{
    public const int ColorChannelCount = 4;   // 実験時に1チャンネルの場合は1、RGBだけの場合は3、アルファも含める場合は4
    public const int ClippingMaskMaxCountOnDefault = 36;  // 通常のフレームバッファ1枚あたりのマスク最大数
    public const int ClippingMaskMaxCountOnMultiRenderTexture = 32;   // フレームバッファが2枚以上ある場合のフレームバッファ1枚あたりのマスク最大数

    private readonly OpenGLApi GL;

    /// <summary>
    /// モデルが参照するテクスチャとレンダラでバインドしているテクスチャとのマップ
    /// </summary>
    private readonly Dictionary<int, int> _textures;

    /// <summary>已经下发给纹理的各向异性值（-1 = 尚未下发）：只在纹理变化后重新设置一次</summary>
    private float _anisotropyApplied = -1f;

    /// <summary>每帧保存 / 恢复视口用的缓冲（复用，避免逐帧分配）</summary>
    private readonly int[] _lastViewport = new int[4];

    /// <summary>
    /// 描画オブジェクトのインデックスを描画順に並べたリスト
    /// </summary>
    private readonly int[] _sortedObjectsIndexList;
    /// <summary>
    /// 描画オブジェクトの種別を描画順に並べたリスト
    /// </summary>
    private readonly DrawableObjectType[] _sortedObjectsTypeList;
    /// <summary>
    /// OpenGLのステートを保持するオブジェクト
    /// </summary>
    private readonly CubismRendererProfile_OpenGLES2 _rendererProfile;

    /// <summary>
    /// Drawable 用クリッピングマスク管理オブジェクト
    /// </summary>
    private CubismClippingManager_OpenGLES2? _drawableClippingManager;
    /// <summary>
    /// Offscreen 用クリッピングマスク管理オブジェクト
    /// </summary>
    private CubismClippingManager_OpenGLES2? _offscreenClippingManager;

    /// <summary>
    /// マスクテクスチャに描画するためのクリッピングコンテキスト
    /// </summary>
    internal CubismClippingContext? ClippingContextBufferForMask { get; set; }
    /// <summary>
    /// Drawable 描画用のクリッピングコンテキスト
    /// </summary>
    internal CubismClippingContext? ClippingContextBufferForDrawable { get; set; }
    /// <summary>
    /// Offscreen 描画用のクリッピングコンテキスト
    /// </summary>
    internal CubismClippingContext? ClippingContextBufferForOffscreen { get; set; }

    internal CubismShader_OpenGLES2 Shader;

    /// <summary>
    /// Drawable 用マスクバッファ
    /// </summary>
    private readonly List<CubismRenderTarget_OpenGLES2> _drawableMasks = [];
    /// <summary>
    /// Offscreen 用マスクバッファ
    /// </summary>
    private readonly List<CubismRenderTarget_OpenGLES2> _offscreenMasks = [];
    /// <summary>
    /// モデル描画用レンダーターゲット（TextureBarrier 非対応環境では2枚）
    /// </summary>
    private readonly List<CubismRenderTarget_OpenGLES2> _modelRenderTargets = [];
    /// <summary>
    /// オフスクリーンレンダーターゲット
    /// </summary>
    private readonly List<CubismOffscreenRenderTarget_OpenGLES2> _offscreenList = [];

    private CubismOffscreenRenderTarget_OpenGLES2? _currentOffscreen;
    private int _currentFBO;
    private int _modelRootFBO;
    private readonly int _modelRenderTargetWidth;
    private readonly int _modelRenderTargetHeight;

    internal CubismOffscreenRenderTarget_OpenGLES2? CurrentOffscreen => _currentOffscreen;

    internal int VertexArray { get; private set; }

    // 每个 drawable 一组独立网格缓冲。
    // 索引与 UV 是静态数据（加载后永不变形），只在首次绘制时上传一次；
    // 顶点位置每帧随动作形变，用独立动态缓冲按固定容量原地更新。
    private int[] _posBuffers = [];
    private int[] _uvBuffers = [];
    private int[] _indexBuffers = [];
    private bool[] _meshPrepared = [];

    // 全画面クアッド用バッファ（コピー / オフスクリーン合成）
    private int _quadPositionBuffer;
    private int _quadUvBuffer;
    private int _quadReverseUvBuffer;
    private int _quadIndexBuffer;

    /// <summary>
    /// Tegraプロセッサ対応。拡張方式による描画の有効・無効
    /// </summary>
    public void SetExtShaderMode(bool extMode, bool extPAMode = false)
    {
        Shader.SetExtShaderMode(extMode, extPAMode);
        Shader.ReleaseShaderProgram();
    }

    private readonly LAppDelegate _lapp;

    public unsafe CubismRenderer_OpenGLES2(OpenGLApi gl, LAppDelegate lapp, CubismModel model, int maskBufferCount = 1) : base(model)
    {
        GL = gl;
        Shader = new(gl);
        _lapp = lapp;
        _rendererProfile = new(gl);
        _textures = new Dictionary<int, int>(32);

        VertexArray = GL.GenVertexArray();

        // 按 drawable 数量预分配缓冲句柄数组（缓冲本身在首次绘制时懒创建）
        var drawableCount = model.GetDrawableCount();
        _posBuffers = new int[drawableCount];
        _uvBuffers = new int[drawableCount];
        _indexBuffers = new int[drawableCount];
        _meshPrepared = new bool[drawableCount];

        // 1未満は1に補正する
        if (maskBufferCount < 1)
        {
            maskBufferCount = 1;
            CubismLog.Warning("[Live2D OpenGL]The number of render textures must be an integer greater than or equal to 1. Set the number of render textures to 1.");
        }

        _modelRenderTargetWidth = (int)model.GetCanvasWidthPixel();
        _modelRenderTargetHeight = (int)model.GetCanvasHeightPixel();
        if (_modelRenderTargetWidth <= 0) _modelRenderTargetWidth = 512;
        if (_modelRenderTargetHeight <= 0) _modelRenderTargetHeight = 512;

        CreateQuadBuffers();

        // モデルバッファ（ブレンドモード有効時）
        if (model.IsBlendModeEnabled())
        {
            for (int i = 0; i < 2; ++i)
            {
                var renderTarget = new CubismRenderTarget_OpenGLES2(GL);
                renderTarget.CreateRenderTarget(_modelRenderTargetWidth, _modelRenderTargetHeight);
                _modelRenderTargets.Add(renderTarget);
            }
        }

        // Drawable クリッピングマスク
        if (model.IsUsingMasking())
        {
            _drawableClippingManager = new CubismClippingManager_OpenGLES2(GL);
            _drawableClippingManager.Initialize(model, maskBufferCount, DrawableObjectType.Drawable);

            for (int i = 0; i < maskBufferCount; ++i)
            {
                var mask = new CubismRenderTarget_OpenGLES2(GL);
                mask.CreateRenderTarget((int)_drawableClippingManager.ClippingMaskBufferSize.X, (int)_drawableClippingManager.ClippingMaskBufferSize.Y, 0, true);
                _drawableMasks.Add(mask);
            }
        }

        // Offscreen クリッピングマスク
        if (model.IsUsingMaskingForOffscreen())
        {
            _offscreenClippingManager = new CubismClippingManager_OpenGLES2(GL);
            _offscreenClippingManager.Initialize(model, maskBufferCount, DrawableObjectType.Offscreen);

            for (int i = 0; i < maskBufferCount; ++i)
            {
                var mask = new CubismRenderTarget_OpenGLES2(GL);
                mask.CreateRenderTarget((int)_offscreenClippingManager.ClippingMaskBufferSize.X, (int)_offscreenClippingManager.ClippingMaskBufferSize.Y, 0, true);
                _offscreenMasks.Add(mask);
            }
        }

        // オフスクリーン
        int offscreenCount = model.GetOffscreenCount();
        if (offscreenCount > 0)
        {
            for (int i = 0; i < offscreenCount; ++i)
            {
                var renderTarget = new CubismOffscreenRenderTarget_OpenGLES2(GL);
                renderTarget.SetOffscreenIndex(i);
                _offscreenList.Add(renderTarget);
            }
            SetupParentOffscreens(model, offscreenCount);
        }

        _sortedObjectsIndexList = new int[drawableCount + offscreenCount];
        _sortedObjectsTypeList = new DrawableObjectType[drawableCount + offscreenCount];
    }

    /// <summary>
    /// 全画面クアッド用のバッファを生成する
    /// </summary>
    private unsafe void CreateQuadBuffers()
    {
        ReadOnlySpan<float> positions = [-1.0f, -1.0f, 1.0f, -1.0f, -1.0f, 1.0f, 1.0f, 1.0f];
        ReadOnlySpan<float> uvs = [0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f];
        ReadOnlySpan<float> reverseUvs = [0.0f, 1.0f, 1.0f, 1.0f, 0.0f, 0.0f, 1.0f, 0.0f];
        ReadOnlySpan<ushort> indices = [0, 1, 2, 2, 1, 3];

        fixed (float* posPtr = positions)
        fixed (float* uvPtr = uvs)
        fixed (float* revPtr = reverseUvs)
        fixed (ushort* idxPtr = indices)
        {
            _quadPositionBuffer = GL.GenBuffer();
            GL.BindBuffer(GL.GL_ARRAY_BUFFER, _quadPositionBuffer);
            GL.BufferData(GL.GL_ARRAY_BUFFER, positions.Length * sizeof(float), (nint)posPtr, GL.GL_STATIC_DRAW);

            _quadUvBuffer = GL.GenBuffer();
            GL.BindBuffer(GL.GL_ARRAY_BUFFER, _quadUvBuffer);
            GL.BufferData(GL.GL_ARRAY_BUFFER, uvs.Length * sizeof(float), (nint)uvPtr, GL.GL_STATIC_DRAW);

            _quadReverseUvBuffer = GL.GenBuffer();
            GL.BindBuffer(GL.GL_ARRAY_BUFFER, _quadReverseUvBuffer);
            GL.BufferData(GL.GL_ARRAY_BUFFER, reverseUvs.Length * sizeof(float), (nint)revPtr, GL.GL_STATIC_DRAW);

            _quadIndexBuffer = GL.GenBuffer();
            GL.BindBuffer(GL.GL_ELEMENT_ARRAY_BUFFER, _quadIndexBuffer);
            GL.BufferData(GL.GL_ELEMENT_ARRAY_BUFFER, indices.Length * sizeof(ushort), (nint)idxPtr, GL.GL_STATIC_DRAW);
        }
    }

    /// <summary>
    /// 親オフスクリーンを設定する
    /// </summary>
    private unsafe void SetupParentOffscreens(CubismModel model, int offscreenCount)
    {
        for (int offscreenIndex = 0; offscreenIndex < offscreenCount; ++offscreenIndex)
        {
            CubismOffscreenRenderTarget_OpenGLES2? parentOffscreen = null;
            int ownerIndex = model.GetOffscreenOwnerIndices()[offscreenIndex];
            int parentIndex = model.GetPartParentPartIndex(ownerIndex);

            while (parentIndex != CubismModel.CubismNoIndex_Parent)
            {
                for (int i = 0; i < offscreenCount; ++i)
                {
                    if (model.GetOffscreenOwnerIndices()[_offscreenList[i].OffscreenIndex] != parentIndex)
                    {
                        continue;
                    }
                    parentOffscreen = _offscreenList[i];
                    break;
                }

                if (parentOffscreen != null)
                {
                    break;
                }

                parentIndex = model.GetPartParentPartIndex(parentIndex);
            }

            _offscreenList[offscreenIndex].SetParentPartOffscreen(parentOffscreen);
        }
    }

    /// <summary>
    /// OpenGLテクスチャのバインド処理
    /// CubismRendererにテクスチャを設定し、CubismRenderer中でその画像を参照するためのIndex値を戻り値とする
    /// </summary>
    public void BindTexture(int modelTextureNo, int glTextureNo)
    {
        _textures[modelTextureNo] = glTextureNo;
        _anisotropyApplied = -1f; // 换了纹理，下一帧重新下发一次各向异性
    }

    /// <summary>
    /// OpenGLにバインドされたテクスチャのリストを取得する
    /// </summary>
    public Dictionary<int, int> GetBindedTextures()
    {
        return _textures;
    }

    /// <summary>
    /// クリッピングマスクバッファのサイズを設定する
    /// マスク用のFrameBufferを破棄・再作成するため処理コストは高い。
    /// </summary>
    public unsafe void SetClippingMaskBufferSize(float width, float height)
    {
        if (_drawableClippingManager != null)
        {
            int renderTextureCount = _drawableClippingManager.RenderTextureCount;

            _drawableClippingManager = new CubismClippingManager_OpenGLES2(GL);
            _drawableClippingManager.SetClippingMaskBufferSize(width, height);
            _drawableClippingManager.Initialize(Model, renderTextureCount, DrawableObjectType.Drawable);
        }

        // Offscreen 遮罩也要换掉管理器：缓冲本身在 DoDrawModel 里按尺寸差异懒重建，
        // 但 ClippingMaskBufferSize 挂在管理器上，不换管理器尺寸永远不会变
        if (_offscreenClippingManager != null)
        {
            int offscreenRenderTextureCount = _offscreenClippingManager.RenderTextureCount;

            _offscreenClippingManager = new CubismClippingManager_OpenGLES2(GL);
            _offscreenClippingManager.SetClippingMaskBufferSize(width, height);
            _offscreenClippingManager.Initialize(Model, offscreenRenderTextureCount, DrawableObjectType.Offscreen);
        }
    }

    /// <summary>
    /// Drawable 用クリッピングマスクのバッファを取得する
    /// </summary>
    public CubismRenderTarget_OpenGLES2 GetDrawableMaskBuffer(int index)
    {
        return _drawableMasks[index];
    }

    /// <summary>
    /// Offscreen 用クリッピングマスクのバッファを取得する
    /// </summary>
    public CubismRenderTarget_OpenGLES2 GetOffscreenMaskBuffer(int index)
    {
        return _offscreenMasks[index];
    }

    public bool IsGeneratingMask()
    {
        return ClippingContextBufferForMask != null;
    }

    /// <summary>
    /// Drawable を描画する。
    /// </summary>
    internal unsafe void DrawMeshOpenGL(CubismModel model, int index)
    {
        if (_textures[model.GetDrawableTextureIndex(index)] == 0) return;    // モデルが参照するテクスチャがバインドされていない場合は描画をスキップする

        // 裏面描画の有効・無効
        if (IsCulling)
        {
            GL.Enable(GL.GL_CULL_FACE);
        }
        else
        {
            GL.Disable(GL.GL_CULL_FACE);
        }

        GL.FrontFace(GL.GL_CCW);    // Cubism SDK OpenGLはマスク・アートメッシュ共にCCWが表面

        var vertexCount = model.GetDrawableVertexCount(index);
        var vertexArray = model.GetDrawableVertices(index);
        var uvArray = (float*)model.GetDrawableVertexUvs(index);
        int indexCount = model.GetDrawableVertexIndexCount(index);
        ushort* indexArray = model.GetDrawableVertexIndices(index);

        EnsureMeshBuffers(index, vertexCount, indexCount, uvArray, indexArray);

        GL.BindVertexArray(VertexArray);

        GL.BindBuffer(GL.GL_ARRAY_BUFFER, _posBuffers[index]);
        GL.BufferSubData(GL.GL_ARRAY_BUFFER, 0, (nint)(vertexCount * 2 * sizeof(float)), vertexArray);

        if (IsGeneratingMask())  // マスク生成時
        {
            Shader.SetupShaderProgramForMask(this, model, index);
        }
        else
        {
            Shader.SetupShaderProgramForDrawable(this, model, index);
        }

        // ブレンドモードのコピー処理で要素バッファが切り替わる場合があるため、
        // シェーダ設定後に必ずこの Drawable のインデックスバッファを再バインドする
        GL.BindBuffer(GL.GL_ELEMENT_ARRAY_BUFFER, _indexBuffers[index]);
        GL.DrawElements(GL.GL_TRIANGLES, indexCount, GL.GL_UNSIGNED_SHORT, 0);

        ClippingContextBufferForDrawable = null;
        ClippingContextBufferForMask = null;
    }

    /// <summary>
    /// drawable の网格缓冲就绪（每个 drawable 只执行一次）。
    /// </summary>
    private unsafe void EnsureMeshBuffers(int index, int vertexCount, int indexCount, float* uvArray, ushort* indexArray)
    {
        if (_meshPrepared[index]) return;
        _meshPrepared[index] = true;

        _posBuffers[index] = GL.GenBuffer();
        GL.BindBuffer(GL.GL_ARRAY_BUFFER, _posBuffers[index]);
        GL.BufferData(GL.GL_ARRAY_BUFFER, vertexCount * 2 * sizeof(float), IntPtr.Zero, GL.GL_DYNAMIC_DRAW);

        _uvBuffers[index] = GL.GenBuffer();
        GL.BindBuffer(GL.GL_ARRAY_BUFFER, _uvBuffers[index]);
        GL.BufferData(GL.GL_ARRAY_BUFFER, vertexCount * 2 * sizeof(float), (nint)uvArray, GL.GL_STATIC_DRAW);

        _indexBuffers[index] = GL.GenBuffer();
        GL.BindBuffer(GL.GL_ELEMENT_ARRAY_BUFFER, _indexBuffers[index]);
        GL.BufferData(GL.GL_ELEMENT_ARRAY_BUFFER, indexCount * sizeof(ushort), (nint)indexArray, GL.GL_STATIC_DRAW);
    }

    /// <summary>drawable の頂点位置バッファ。</summary>
    internal int GetPositionBuffer(int index) => _posBuffers[index];
    /// <summary>drawable の UV バッファ。</summary>
    internal int GetUvBuffer(int index) => _uvBuffers[index];

    /// <summary>
    /// 全画面クアッドの頂点属性を設定する
    /// </summary>
    internal void BindQuadAttributes(CubismShaderSet shaderSet, bool reverseUv)
    {
        GL.BindVertexArray(VertexArray);

        GL.EnableVertexAttribArray(shaderSet.AttributePositionLocation);
        GL.BindBuffer(GL.GL_ARRAY_BUFFER, _quadPositionBuffer);
        GL.VertexAttribPointer(shaderSet.AttributePositionLocation, 2, GL.GL_FLOAT, false, 2 * sizeof(float), 0);

        GL.EnableVertexAttribArray(shaderSet.AttributeTexCoordLocation);
        GL.BindBuffer(GL.GL_ARRAY_BUFFER, reverseUv ? _quadReverseUvBuffer : _quadUvBuffer);
        GL.VertexAttribPointer(shaderSet.AttributeTexCoordLocation, 2, GL.GL_FLOAT, false, 2 * sizeof(float), 0);

        GL.BindBuffer(GL.GL_ELEMENT_ARRAY_BUFFER, _quadIndexBuffer);
    }

    /// <summary>
    /// 全画面クアッドを描画する
    /// </summary>
    internal void DrawQuad()
    {
        GL.DrawElements(GL.GL_TRIANGLES, 6, GL.GL_UNSIGNED_SHORT, 0);
    }

    /// <summary>
    /// 任意のレンダーターゲットをコピーする
    /// </summary>
    internal CubismRenderTarget_OpenGLES2 CopyRenderTarget(CubismRenderTarget_OpenGLES2 srcBuffer)
    {
        // モデルバッファが無い場合はコピーできない
        if (_modelRenderTargets.Count < 2)
        {
            return srcBuffer;
        }

        var dst = _modelRenderTargets[1];
        dst.BeginDraw();
        GL.Viewport(0, 0, _modelRenderTargetWidth, _modelRenderTargetHeight);
        dst.Clear(0.0f, 0.0f, 0.0f, 0.0f);

        BindQuadAttributes(Shader.CopyShader, reverseUv: false);
        Shader.CopyTexture(srcBuffer.ColorBuffer, GL.GL_ONE, GL.GL_ONE_MINUS_SRC_ALPHA,
            GL.GL_ONE, GL.GL_ONE_MINUS_SRC_ALPHA, new CubismTextureColor(1.0f, 1.0f, 1.0f, 1.0f));
        DrawQuad();

        dst.EndDraw();
        return dst;
    }

    /// <summary>
    /// モデルバッファをコピーする
    /// </summary>
    internal CubismRenderTarget_OpenGLES2 CopyOffscreenRenderTarget()
    {
        return CopyRenderTarget(_modelRenderTargets[0]);
    }

    /// <summary>
    /// 描画開始時の追加処理。
    /// </summary>
    internal void PreDraw()
    {
        GL.Disable(GL.GL_SCISSOR_TEST);
        GL.Disable(GL.GL_STENCIL_TEST);
        GL.Disable(GL.GL_DEPTH_TEST);

        GL.Enable(GL.GL_BLEND);
        GL.ColorMask(true, true, true, true);

        if (GL.IsPhoneES2)
        {
            GL.BindVertexArrayOES(0);
        }

        GL.BindBuffer(GL.GL_ELEMENT_ARRAY_BUFFER, 0);
        GL.BindBuffer(GL.GL_ARRAY_BUFFER, 0);
    }

    protected override void SaveProfile()
    {
        _rendererProfile.Save();
    }

    protected override void RestoreProfile()
    {
        _rendererProfile.Restore();
    }

    protected override unsafe void DoDrawModel()
    {
        Shader.GenerateShaders();

        // 各向异性只在纹理 / 设置变化后下发一次：原先放在每帧被调用 4~5 次的 PreDraw 里，
        // 等于每帧重复数十次 BindTexture + TexParameterf（ANGLE 下每次都要走一层翻译）
        if (Anisotropy > 0.0f && _anisotropyApplied != Anisotropy)
        {
            _anisotropyApplied = Anisotropy;
            foreach (int texture in _textures.Values)
            {
                GL.BindTexture(GL.GL_TEXTURE_2D, texture);
                GL.TexParameterf(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_MAX_ANISOTROPY_EXT, Anisotropy);
            }
        }

        BeforeDrawModelRenderTarget();

        int lastFBO;
        GL.GetIntegerv(GL.GL_FRAMEBUFFER_BINDING, out lastFBO);
        GL.GetIntegerv(GL.GL_VIEWPORT, _lastViewport);

        //------------ Drawable クリッピングマスク ------------
        if (_drawableClippingManager != null)
        {
            PreDraw();

            for (int i = 0; i < _drawableClippingManager.RenderTextureCount; ++i)
            {
                if (_drawableMasks[i].BufferWidth != (int)_drawableClippingManager.ClippingMaskBufferSize.X ||
                    _drawableMasks[i].BufferHeight != (int)_drawableClippingManager.ClippingMaskBufferSize.Y)
                {
                    _drawableMasks[i].CreateRenderTarget(
                        (int)_drawableClippingManager.ClippingMaskBufferSize.X,
                        (int)_drawableClippingManager.ClippingMaskBufferSize.Y,
                        0, true);
                }
            }

            if (UseHighPrecisionMask)
            {
                _drawableClippingManager.SetupMatrixForHighPrecision(Model, false, DrawableObjectType.Drawable);
            }
            else
            {
                _drawableClippingManager.SetupClippingContext(Model, this, lastFBO, _lastViewport, DrawableObjectType.Drawable);
            }
        }

        //------------ Offscreen クリッピングマスク ------------
        if (_offscreenClippingManager != null)
        {
            PreDraw();

            for (int i = 0; i < _offscreenClippingManager.RenderTextureCount; ++i)
            {
                if (_offscreenMasks[i].BufferWidth != (int)_offscreenClippingManager.ClippingMaskBufferSize.X ||
                    _offscreenMasks[i].BufferHeight != (int)_offscreenClippingManager.ClippingMaskBufferSize.Y)
                {
                    _offscreenMasks[i].CreateRenderTarget(
                        (int)_offscreenClippingManager.ClippingMaskBufferSize.X,
                        (int)_offscreenClippingManager.ClippingMaskBufferSize.Y,
                        0, true);
                }
            }

            if (UseHighPrecisionMask)
            {
                _offscreenClippingManager.SetupMatrixForHighPrecision(Model, false, DrawableObjectType.Offscreen, GetMvpMatrix());
            }
            else
            {
                _offscreenClippingManager.SetupClippingContext(Model, this, lastFBO, _lastViewport, DrawableObjectType.Offscreen);
            }
        }

        // 上記クリッピング処理内でも一度PreDrawを呼ぶので注意!!
        PreDraw();

        if (GL.AlwaysClear)
        {
            var color = _lapp.BGColor;
            GL.ClearColor(color.R, color.G, color.B, color.A);
            GL.Clear(GL.GL_COLOR_BUFFER_BIT | GL.GL_DEPTH_BUFFER_BIT);
        }

        DrawObjectLoop(lastFBO, _lastViewport);

        AfterDrawModelRenderTarget();
    }

    private unsafe void DrawObjectLoop(int lastFBO, int[] lastViewport)
    {
        int drawableCount = Model.GetDrawableCount();
        int offscreenCount = Model.GetOffscreenCount();
        int totalCount = drawableCount + offscreenCount;
        int* renderOrder = Model.GetRenderOrders();

        _currentOffscreen = null;
        _currentFBO = lastFBO;
        _modelRootFBO = lastFBO;

        for (int i = 0; i < totalCount; ++i)
        {
            int order = renderOrder[i];

            if (i < drawableCount)
            {
                _sortedObjectsIndexList[order] = i;
                _sortedObjectsTypeList[order] = DrawableObjectType.Drawable;
            }
            else
            {
                _sortedObjectsIndexList[order] = i - drawableCount;
                _sortedObjectsTypeList[order] = DrawableObjectType.Offscreen;
            }
        }

        for (int i = 0; i < totalCount; ++i)
        {
            int objectIndex = _sortedObjectsIndexList[i];
            var objectType = _sortedObjectsTypeList[i];
            RenderObject(objectIndex, objectType);
        }

        while (_currentOffscreen != null)
        {
            SubmitDrawToParentOffscreen(_currentOffscreen.OffscreenIndex, DrawableObjectType.Offscreen);
        }
    }

    private void RenderObject(int objectIndex, DrawableObjectType objectType)
    {
        switch (objectType)
        {
            case DrawableObjectType.Drawable:
                DrawDrawable(objectIndex);
                break;
            case DrawableObjectType.Offscreen:
                AddOffscreen(objectIndex);
                break;
        }
    }

    private unsafe void DrawDrawable(int drawableIndex)
    {
        if (!Model.GetDrawableDynamicFlagIsVisible(drawableIndex))
        {
            return;
        }

        SubmitDrawToParentOffscreen(drawableIndex, DrawableObjectType.Drawable);

        var clipContext = _drawableClippingManager?.ClippingContextListForDraw[drawableIndex];

        if (clipContext != null && UseHighPrecisionMask)
        {
            int[] preHighPrecisionMaskViewport = new int[4];
            GL.GetIntegerv(GL.GL_VIEWPORT, preHighPrecisionMaskViewport);

            if (clipContext.IsUsing)
            {
                GL.Viewport(0, 0, (int)_drawableClippingManager!.ClippingMaskBufferSize.X, (int)_drawableClippingManager.ClippingMaskBufferSize.Y);

                PreDraw();

                GetDrawableMaskBuffer(clipContext.BufferIndex).BeginDraw(_currentFBO);

                GL.ClearColor(1.0f, 1.0f, 1.0f, 1.0f);
                GL.Clear(GL.GL_COLOR_BUFFER_BIT);
            }

            int clipDrawCount = clipContext.ClippingIdCount;
            for (int index = 0; index < clipDrawCount; ++index)
            {
                int clipDrawIndex = clipContext.ClippingIdList[index];

                if (!Model.GetDrawableDynamicFlagVertexPositionsDidChange(clipDrawIndex))
                {
                    continue;
                }

                IsCulling = Model.GetDrawableCulling(clipDrawIndex);

                ClippingContextBufferForMask = clipContext;

                DrawMeshOpenGL(Model, clipDrawIndex);
            }

            GetDrawableMaskBuffer(clipContext.BufferIndex).EndDraw();
            ClippingContextBufferForMask = null;
            GL.Viewport(preHighPrecisionMaskViewport[0], preHighPrecisionMaskViewport[1],
                preHighPrecisionMaskViewport[2], preHighPrecisionMaskViewport[3]);

            PreDraw();
        }

        ClippingContextBufferForDrawable = clipContext;

        IsCulling = Model.GetDrawableCulling(drawableIndex);

        DrawMeshOpenGL(Model, drawableIndex);
    }

    private unsafe void SubmitDrawToParentOffscreen(int objectIndex, DrawableObjectType objectType)
    {
        if (_currentOffscreen == null || objectIndex == CubismModel.CubismNoIndex_Offscreen)
        {
            return;
        }

        int currentOwnerIndex = Model.GetOffscreenOwnerIndices()[_currentOffscreen.OffscreenIndex];
        if (currentOwnerIndex == CubismModel.CubismNoIndex_Offscreen)
        {
            return;
        }

        int targetParentIndex;
        switch (objectType)
        {
            case DrawableObjectType.Drawable:
                targetParentIndex = Model.GetDrawableParentPartIndex(objectIndex);
                break;
            case DrawableObjectType.Offscreen:
                targetParentIndex = Model.GetPartParentPartIndex(Model.GetOffscreenOwnerIndices()[objectIndex]);
                break;
            default:
                return;
        }

        while (targetParentIndex != CubismModel.CubismNoIndex_Parent)
        {
            if (targetParentIndex == currentOwnerIndex)
            {
                return;
            }
            targetParentIndex = Model.GetPartParentPartIndex(targetParentIndex);
        }

        DrawOffscreen(_currentOffscreen);

        SubmitDrawToParentOffscreen(objectIndex, objectType);
    }

    private unsafe void AddOffscreen(int offscreenIndex)
    {
        if (_currentOffscreen != null && _currentOffscreen.OffscreenIndex != offscreenIndex)
        {
            bool isParent = false;
            int ownerIndex = Model.GetOffscreenOwnerIndices()[offscreenIndex];
            int parentIndex = Model.GetPartParentPartIndex(ownerIndex);

            int currentOffscreenIndex = _currentOffscreen.OffscreenIndex;
            int currentOffscreenOwnerIndex = Model.GetOffscreenOwnerIndices()[currentOffscreenIndex];
            while (parentIndex != CubismModel.CubismNoIndex_Parent)
            {
                if (parentIndex == currentOffscreenOwnerIndex)
                {
                    isParent = true;
                    break;
                }
                parentIndex = Model.GetPartParentPartIndex(parentIndex);
            }

            if (!isParent)
            {
                SubmitDrawToParentOffscreen(offscreenIndex, DrawableObjectType.Offscreen);
            }
        }

        var offscreen = _offscreenList[offscreenIndex];
        offscreen.SetOffscreenRenderTarget(_modelRenderTargetWidth, _modelRenderTargetHeight);

        var oldOffscreen = offscreen.ParentPartOffscreen;
        offscreen.SetOldOffscreen(oldOffscreen);

        int oldFBO = oldOffscreen != null ? oldOffscreen.RenderTarget.RenderTexture : 0;
        if (oldFBO == 0)
        {
            oldFBO = _modelRootFBO;
        }

        offscreen.RenderTarget.BeginDraw(oldFBO);
        GL.Viewport(0, 0, _modelRenderTargetWidth, _modelRenderTargetHeight);
        offscreen.RenderTarget.Clear(0.0f, 0.0f, 0.0f, 0.0f);

        _currentOffscreen = offscreen;
        _currentFBO = offscreen.RenderTarget.RenderTexture;
    }

    private unsafe void DrawOffscreen(CubismOffscreenRenderTarget_OpenGLES2 currentOffscreen)
    {
        int offscreenIndex = currentOffscreen.OffscreenIndex;
        var clipContext = _offscreenClippingManager?.ClippingContextListForOffscreen[offscreenIndex];

        if (clipContext != null && UseHighPrecisionMask)
        {
            int[] preHighPrecisionMaskViewport = new int[4];
            GL.GetIntegerv(GL.GL_VIEWPORT, preHighPrecisionMaskViewport);

            if (clipContext.IsUsing)
            {
                GL.Viewport(0, 0, (int)_offscreenClippingManager!.ClippingMaskBufferSize.X, (int)_offscreenClippingManager.ClippingMaskBufferSize.Y);

                PreDraw();

                GetOffscreenMaskBuffer(clipContext.BufferIndex).BeginDraw(_currentFBO);

                GL.ClearColor(1.0f, 1.0f, 1.0f, 1.0f);
                GL.Clear(GL.GL_COLOR_BUFFER_BIT);
            }

            int clipDrawCount = clipContext.ClippingIdCount;
            for (int index = 0; index < clipDrawCount; index++)
            {
                int clipDrawIndex = clipContext.ClippingIdList[index];

                if (!Model.GetDrawableDynamicFlagVertexPositionsDidChange(clipDrawIndex))
                {
                    continue;
                }

                IsCulling = Model.GetDrawableCulling(clipDrawIndex);

                ClippingContextBufferForMask = clipContext;

                DrawMeshOpenGL(Model, clipDrawIndex);
            }

            GetOffscreenMaskBuffer(clipContext.BufferIndex).EndDraw();
            ClippingContextBufferForMask = null;
            GL.Viewport(preHighPrecisionMaskViewport[0], preHighPrecisionMaskViewport[1],
                preHighPrecisionMaskViewport[2], preHighPrecisionMaskViewport[3]);

            PreDraw();
        }

        ClippingContextBufferForOffscreen = clipContext;

        IsCulling = Model.GetOffscreenCulling(offscreenIndex);

        currentOffscreen.RenderTarget.EndDraw();
        _currentOffscreen = _currentOffscreen?.OldOffscreen;
        _currentFBO = currentOffscreen.RenderTarget.OldFBO;

        Shader.SetupShaderProgramForOffscreen(this, Model, currentOffscreen);
        DrawQuad();

        currentOffscreen.StopUsingRenderTexture();
        ClippingContextBufferForOffscreen = null;
        ClippingContextBufferForMask = null;
    }

    private void BeforeDrawModelRenderTarget()
    {
        if (_modelRenderTargets.Count == 0)
        {
            return;
        }

        for (int i = 0; i < _modelRenderTargets.Count; ++i)
        {
            if (_modelRenderTargets[i].BufferWidth != _modelRenderTargetWidth ||
                _modelRenderTargets[i].BufferHeight != _modelRenderTargetHeight)
            {
                _modelRenderTargets[i].CreateRenderTarget(_modelRenderTargetWidth, _modelRenderTargetHeight);
            }
        }

        _modelRenderTargets[0].BeginDraw();
        GL.Viewport(0, 0, _modelRenderTargetWidth, _modelRenderTargetHeight);
        _modelRenderTargets[0].Clear(0.0f, 0.0f, 0.0f, 0.0f);
    }

    private void AfterDrawModelRenderTarget()
    {
        if (_modelRenderTargets.Count == 0)
        {
            return;
        }

        _modelRenderTargets[0].EndDraw();

        BindQuadAttributes(Shader.CopyShader, reverseUv: false);
        Shader.SetupShaderProgramForOffscreenRenderTarget(this);
        DrawQuad();
    }

    public override void Dispose()
    {
        Shader.ReleaseShaderProgram();

        foreach (var buffer in _drawableMasks)
            buffer.DestroyRenderTarget();
        _drawableMasks.Clear();

        foreach (var buffer in _offscreenMasks)
            buffer.DestroyRenderTarget();
        _offscreenMasks.Clear();

        foreach (var buffer in _modelRenderTargets)
            buffer.DestroyRenderTarget();
        _modelRenderTargets.Clear();

        foreach (var buffer in _offscreenList)
            buffer.Destroy();
        _offscreenList.Clear();

        foreach (var buffer in _posBuffers)
            if (buffer != 0) GL.DeleteBuffer(buffer);
        foreach (var buffer in _uvBuffers)
            if (buffer != 0) GL.DeleteBuffer(buffer);
        foreach (var buffer in _indexBuffers)
            if (buffer != 0) GL.DeleteBuffer(buffer);
        _posBuffers = [];
        _uvBuffers = [];
        _indexBuffers = [];
        _meshPrepared = [];

        foreach (var buffer in new[] { _quadPositionBuffer, _quadUvBuffer, _quadReverseUvBuffer, _quadIndexBuffer })
            if (buffer != 0) GL.DeleteBuffer(buffer);

        if (VertexArray != 0)
        {
            GL.DeleteVertexArray(VertexArray);
            VertexArray = 0;
        }
    }

    public int GetBindedTextureId(int textureId)
    {
        return (_textures[textureId] != 0) ? _textures[textureId] : -1;
    }
}
