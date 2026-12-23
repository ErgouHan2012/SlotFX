#requires -Version 7.6
param([Parameter(Mandatory)][string] $DalamudLibPath, [Parameter(Mandatory)][string] $Source, [Parameter(Mandatory)][string] $Destination)
$ErrorActionPreference='Stop'
if(!('SlotFX.Build.ShaderCompiler' -as [Type])){
    $terra=Join-Path $DalamudLibPath 'TerraFX.Interop.Windows.dll'
    [void][Reflection.Assembly]::LoadFrom($terra)
    Add-Type -ReferencedAssemblies $terra -CompilerOptions '/unsafe' -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DirectX;

namespace SlotFX.Build {
  public static unsafe class ShaderCompiler {
    public static byte[] Build(byte[] source, string main, string profile) {
      var a=Encoding.ASCII.GetBytes(main+"\0");
      var b=Encoding.ASCII.GetBytes(profile+"\0");
      ID3DBlob* code=null;
      ID3DBlob* error=null;
      try {
        fixed(byte* src=source,entry=a,target=b) {
          var hr=D3DCompile(src,(nuint)source.Length,null,null,null,(sbyte*)entry,(sbyte*)target,0,0,&code,&error);
          if(hr.Value<0) {
            string message=error==null?main:Marshal.PtrToStringAnsi((nint)error->GetBufferPointer());
            throw new InvalidOperationException(message);
          }
        }
        return new ReadOnlySpan<byte>(code->GetBufferPointer(),checked((int)code->GetBufferSize())).ToArray();
      } finally {
        if(code!=null)code->Release();
        if(error!=null)error->Release();
      }
    }
  }
}
'@
}
[void][IO.Directory]::CreateDirectory($Destination)
$sourceBytes=[Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($Source))
foreach($name in 'VertexMain','PixelMain','BlitVS','BlitPS','TransparentPS','CompositePS','ReducePS','BlurXPS','BlurYPS','LightPS','PresentPS','PresentSrgbPS',
    'OpaqueSurfacePS','TransparentSurfacePS','LuminousSurfacePS'){
    $target=if($name -in 'VertexMain','BlitVS'){'vs_5_0'}else{'ps_5_0'}
    $bytes=[SlotFX.Build.ShaderCompiler]::Build($sourceBytes,$name,$target)
    $filename=Join-Path $Destination "$name.cso"
    [IO.File]::WriteAllBytes($filename,$bytes)
    Get-Item -LiteralPath $filename
}
