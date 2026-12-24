using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace PhoneLink.Video;

/// <summary>
/// Low-latency Direct3D 11 presenter. Frames are uploaded once to a GPU texture;
/// scaling and saturation are performed by a pixel shader instead of per-pixel CPU work.
/// </summary>
public sealed class D3D11VideoRenderer : IDisposable
{
    private const string ShaderSource = """
        Texture2D VideoFrame : register(t0);
        SamplerState VideoSampler : register(s0);
        cbuffer ColorControls : register(b0) { float Saturation; float3 Padding; };

        struct VSOutput { float4 Position : SV_POSITION; float2 UV : TEXCOORD0; };

        VSOutput VS(uint vertexId : SV_VertexID)
        {
            VSOutput output;
            float2 position = vertexId == 0 ? float2(-1.0, -1.0) :
                              vertexId == 1 ? float2(-1.0,  3.0) :
                                              float2( 3.0, -1.0);
            output.Position = float4(position, 0.0, 1.0);
            output.UV = float2((position.x + 1.0) * 0.5, (1.0 - position.y) * 0.5);
            return output;
        }

        float4 PS(VSOutput input) : SV_TARGET
        {
            float4 color = VideoFrame.Sample(VideoSampler, input.UV);
            float luminance = dot(color.rgb, float3(0.2126, 0.7152, 0.0722));
            float3 gray = float3(luminance, luminance, luminance);
            return float4(saturate(lerp(gray, color.rgb, Saturation)), color.a);
        }
        """;

    private readonly object _gate = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _backBufferView;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11SamplerState? _sampler;
    private ID3D11Buffer? _colorControls;
    private ID3D11Texture2D? _frameTexture;
    private ID3D11ShaderResourceView? _frameView;
    private IntPtr _hwnd;
    private int _clientWidth;
    private int _clientHeight;
    private int _frameWidth;
    private int _frameHeight;
    private float _saturation = 1f;
    private bool _disposed;

    public bool IsInitialized { get { lock (_gate) return _swapChain is not null; } }

    public void Initialize(IntPtr hwnd, int width, int height)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_swapChain is not null) return;
            _hwnd = hwnd;
            _clientWidth = Math.Max(1, width);
            _clientHeight = Math.Max(1, height);

            D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                out _device!,
                out _context!).CheckError();

            using var factory = CreateDXGIFactory1<IDXGIFactory2>();
            var description = new SwapChainDescription1
            {
                Width = (uint)_clientWidth,
                Height = (uint)_clientHeight,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SwapEffect = SwapEffect.FlipDiscard,
                SampleDescription = new SampleDescription(1, 0),
                AlphaMode = AlphaMode.Ignore
            };
            _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, description);
            factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);

            var vs = Compiler.Compile(ShaderSource, "VS", "PhoneLinkVideo.hlsl", "vs_4_0");
            var ps = Compiler.Compile(ShaderSource, "PS", "PhoneLinkVideo.hlsl", "ps_4_0");
            _vertexShader = _device.CreateVertexShader(vs.Span);
            _pixelShader = _device.CreatePixelShader(ps.Span);
            _colorControls = _device.CreateBuffer(new BufferDescription(
                16u, BindFlags.ConstantBuffer, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.None, 0));
            _sampler = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MinLOD = 0,
                MaxLOD = float.MaxValue
            });
            CreateBackBuffer();
        }
    }

    private void CreateBackBuffer()
    {
        using var buffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _backBufferView = _device!.CreateRenderTargetView(buffer);
    }

    public void Resize(int width, int height)
    {
        lock (_gate)
        {
            if (_disposed || _swapChain is null) return;
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            if (width == _clientWidth && height == _clientHeight) return;
            _clientWidth = width;
            _clientHeight = height;
            _backBufferView?.Dispose();
            _backBufferView = null;
            _context!.ClearState();
            _swapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            CreateBackBuffer();
        }
    }

    public void SetSaturation(int percent)
    {
        lock (_gate) _saturation = Math.Clamp(percent, 0, 200) / 100f;
    }

    public unsafe void Present(byte[] bgra, int width, int height)
    {
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _device is null || _context is null) return;
            if (width < 2 || height < 2 || bgra.Length < checked(width * height * 4)) return;
            EnsureFrameTexture(width, height);

            var uploadStarted = Stopwatch.GetTimestamp();
            fixed (byte* pixels = bgra)
                _context.UpdateSubresource(_frameTexture!, 0, null, (IntPtr)pixels, (uint)(width * 4), 0u);
            DiagnosticLog.Timing("d3d11_upload", Stopwatch.GetTimestamp() - uploadStarted);

            var saturation = new ColorControls { Value = _saturation };
            _context.UpdateSubresource(in saturation, _colorControls!, 0, 0, 0, null);

            _context.OMSetRenderTargets(_backBufferView!);
            _context.ClearRenderTargetView(_backBufferView!, new Color4(0f, 0f, 0f, 1f));

            var viewport = CalculateViewport(width, height);
            _context.RSSetViewport(viewport);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertexShader);
            _context.PSSetShader(_pixelShader);
            _context.PSSetConstantBuffer(0, _colorControls);
            _context.PSSetShaderResources(0, [_frameView!]);
            _context.PSSetSamplers(0, [_sampler!]);
            var presentStarted = Stopwatch.GetTimestamp();
            _context.Draw(3, 0);
            _context.PSUnsetShaderResource(0);
            _swapChain.Present(0, PresentFlags.None);
            DiagnosticLog.Timing("d3d11_draw_present", Stopwatch.GetTimestamp() - presentStarted);
        }
    }

    private Viewport CalculateViewport(int frameWidth, int frameHeight)
    {
        var clientAspect = _clientWidth / (float)_clientHeight;
        var frameAspect = frameWidth / (float)frameHeight;
        if (clientAspect > frameAspect)
        {
            var width = _clientHeight * frameAspect;
            return new Viewport((_clientWidth - width) * 0.5f, 0, width, _clientHeight, 0, 1);
        }
        else
        {
            var height = _clientWidth / frameAspect;
            return new Viewport(0, (_clientHeight - height) * 0.5f, _clientWidth, height, 0, 1);
        }
    }

    private void EnsureFrameTexture(int width, int height)
    {
        if (_frameTexture is not null && width == _frameWidth && height == _frameHeight) return;
        _frameView?.Dispose();
        _frameTexture?.Dispose();
        _frameWidth = width;
        _frameHeight = height;
        _frameTexture = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });
        _frameView = _device.CreateShaderResourceView(_frameTexture);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorControls
    {
        public float Value;
        private float _padding0;
        private float _padding1;
        private float _padding2;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(D3D11VideoRenderer));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _frameView?.Dispose();
            _frameTexture?.Dispose();
            _sampler?.Dispose();
            _colorControls?.Dispose();
            _pixelShader?.Dispose();
            _vertexShader?.Dispose();
            _backBufferView?.Dispose();
            _swapChain?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _frameView = null;
            _frameTexture = null;
            _sampler = null;
            _colorControls = null;
            _pixelShader = null;
            _vertexShader = null;
            _backBufferView = null;
            _swapChain = null;
            _context = null;
            _device = null;
        }
    }
}
