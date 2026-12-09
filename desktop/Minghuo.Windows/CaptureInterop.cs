using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Minghuo.Windows;

internal static class CaptureInterop
{
    private static readonly Guid InteropId = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid CaptureItemId = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid DxgiDeviceId = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    public static unsafe GraphicsCaptureItem CreateItem(nint window)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out var name));
        try
        {
            var interop = InteropId;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ref interop, out var factory));
            try
            {
                // IGraphicsCaptureItemInterop derives from IUnknown. CreateForWindow is its first method.
                var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3];
                nint item = 0;
                var iid = CaptureItemId;
                Marshal.ThrowExceptionForHR(create(factory, window, &iid, &item));
                try { return GraphicsCaptureItem.FromAbi(item); }
                finally { Marshal.Release(item); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(name); }
    }

    public static IDirect3DDevice CreateDevice()
    {
        const uint bgra = 0x20;
        var hr = D3D11CreateDevice(0, 1, 0, bgra, 0, 0, 7, out var device, out _, 0);
        if (hr < 0)
            hr = D3D11CreateDevice(0, 5, 0, bgra, 0, 0, 7, out device, out _, 0);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var iid = DxgiDeviceId;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out var dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable));
                try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
                finally { Marshal.Release(inspectable); }
            }
            finally { Marshal.Release(dxgi); }
        }
        finally { Marshal.Release(device); }
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string text, int length, out nint result);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, ref Guid iid, out nint factory);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint value);
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint type, nint software, uint flags, nint levels,
        uint levelCount, uint sdkVersion, out nint device, out int level, nint context);
}
