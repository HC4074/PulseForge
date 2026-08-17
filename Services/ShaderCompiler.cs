using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PulseForge.Services;

internal static class ShaderCompiler
{
    private const uint OptimizationLevel3 = 1u << 15;
    private static readonly bool Available = ProbeAvailability();

    public static bool IsAvailable => Available;

    public static unsafe byte[] Compile(uint seed, int complexity)
    {
        var source = BuildSource(seed, complexity);
        var bytes = Encoding.UTF8.GetBytes(source);
        fixed (byte* sourcePtr = bytes)
        {
            var hr = D3DCompile((IntPtr)sourcePtr, (nuint)bytes.Length, "pulseforge.hlsl", IntPtr.Zero, IntPtr.Zero,
                "main", "ps_5_0", OptimizationLevel3, 0, out var code, out var errors);
            try
            {
                if (hr < 0)
                {
                    var detail = errors is null ? $"HRESULT 0x{hr:X8}" : ReadBlobText(errors);
                    throw new InvalidOperationException(detail);
                }
                var length = checked((int)code!.GetBufferSize());
                var compiled = new byte[length];
                Marshal.Copy(code.GetBufferPointer(), compiled, 0, length);
                return SHA256.HashData(compiled);
            }
            finally
            {
                if (code is not null) Marshal.FinalReleaseComObject(code);
                if (errors is not null) Marshal.FinalReleaseComObject(errors);
            }
        }
    }

    private static string BuildSource(uint seed, int complexity)
    {
        var sb = new StringBuilder(12_000);
        sb.AppendLine("cbuffer Inputs : register(b0) { float4 p[64]; uint selector; };\nfloat4 main(float4 pos: SV_Position) : SV_Target {");
        sb.Append("float4 x=p[").Append(seed % 61).AppendLine("] + pos.xxyy * 0.00031;");
        var state = seed | 1u;
        for (var i = 0; i < complexity; i++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            var a = state % 63;
            var b = (state >> 8) % 63;
            var f = 0.91 + (state & 255) / 2048.0;
            switch (i % 5)
            {
                case 0: sb.Append("x=mad(sin(x.wxyz+p[").Append(a).Append("]),").Append(f.ToString("F7", System.Globalization.CultureInfo.InvariantCulture)).Append("f,x);\n"); break;
                case 1: sb.Append("x=frac(x*x.zwxy+p[").Append(b).Append("]*0.0031f);\n"); break;
                case 2: sb.Append("x=lerp(x.yxwz,p[").Append(a).Append("],saturate(dot(x,0.071f)));\n"); break;
                case 3: sb.Append("x=(selector&").Append(1u << (i % 23)).Append(")?sqrt(abs(x)+0.01f):x.zwxy*1.003f;\n"); break;
                default: sb.Append("x+=normalize(abs(p[").Append(b).Append("])+0.001f)*dot(x,x.wzyx);\n"); break;
            }
        }
        sb.AppendLine("return isfinite(dot(x,x)) ? x : float4(1,0,1,1); }");
        return sb.ToString();
    }

    private static string ReadBlobText(ID3DBlob blob)
    {
        var length = checked((int)blob.GetBufferSize());
        var bytes = new byte[length];
        Marshal.Copy(blob.GetBufferPointer(), bytes, 0, length);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private static bool ProbeAvailability()
    {
        if (!NativeLibrary.TryLoad("d3dcompiler_47.dll", out var handle)) return false;
        NativeLibrary.Free(handle);
        return true;
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(IntPtr sourceData, nuint sourceLength, string? sourceName,
        IntPtr defines, IntPtr include, string entryPoint, string target, uint flags1, uint flags2,
        [MarshalAs(UnmanagedType.Interface)] out ID3DBlob? code,
        [MarshalAs(UnmanagedType.Interface)] out ID3DBlob? errorMessages);

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig]
        IntPtr GetBufferPointer();
        [PreserveSig]
        nuint GetBufferSize();
    }
}
