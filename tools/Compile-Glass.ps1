#Requires -Version 5.1
<#
.SYNOPSIS
Compile the library lens with Windows' own HLSL compiler. No Windows SDK or runtime JIT required.
#>
[CmdletBinding()]
param([switch]$Verify)
$ErrorActionPreference = 'Stop'
$optics = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\LovisPlayer.Desktop\Optics'
if (-not ('LovisShaderCompiler' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class LovisShaderCompiler
{
    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig] IntPtr GetBufferPointer();
        [PreserveSig] UIntPtr GetBufferSize();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("d3dcompiler_47.dll", ExactSpelling=true, CallingConvention=CallingConvention.StdCall, CharSet=CharSet.Ansi)]
    private static extern int D3DCompile(byte[] src, UIntPtr bytes, string name, IntPtr defines, IntPtr include,
        string entry, string target, uint flags, uint reserved, out ID3DBlob result, out ID3DBlob errors);

    public static byte[] Compile(byte[] source)
    {
        ID3DBlob code = null, errors = null;
        try
        {
            int hr = D3DCompile(source, (UIntPtr)source.Length, "Lens.hlsl", IntPtr.Zero, IntPtr.Zero,
                "main", "ps_2_0", (1u << 15) | (1u << 18), 0, out code, out errors);
            if (hr < 0) throw new InvalidOperationException(errors == null ? "HLSL compiler failure" :
                Marshal.PtrToStringAnsi(errors.GetBufferPointer()));
            var bytes = new byte[checked((int)code.GetBufferSize().ToUInt32())];
            Marshal.Copy(code.GetBufferPointer(), bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (code != null) Marshal.FinalReleaseComObject(code);
            if (errors != null) Marshal.FinalReleaseComObject(errors);
        }
    }
}
"@
}
$inputPath = Join-Path $optics 'Lens.hlsl'
$outputPath = Join-Path $optics 'Lens.ps'
$bytes = [LovisShaderCompiler]::Compile([IO.File]::ReadAllBytes($inputPath))
if ($Verify) {
    if ([Convert]::ToBase64String($bytes) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($outputPath))) {
        throw 'Lens.ps differs from the local compiler output. Re-run Compile-Glass.ps1 to regenerate the effect.'
    }
} else {
    [IO.File]::WriteAllBytes($outputPath, $bytes)
}
Write-Output "Lens.ps (ps_2_0, $($bytes.Length) bytes) OK"
