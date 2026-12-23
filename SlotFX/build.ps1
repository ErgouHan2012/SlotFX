#requires -Version 7.6
[CmdletBinding()]
param([string] $DalamudLibPath = (Join-Path $env:APPDATA 'XIVLauncherCN\addon\Hooks\dev'),
      [switch] $CheckOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = $PSScriptRoot
$out = Join-Path $root 'out'
$dist = Join-Path $out 'Runtime'
foreach ($p in @($out,$dist)) { [IO.Directory]::CreateDirectory($p) | Out-Null }
$dlls = @('Dalamud','Dalamud.Bindings.ImGui','FFXIVClientStructs','InteropGenerator.Runtime','Lumina','Lumina.Excel','TerraFX.Interop.Windows','HexaGen.Runtime','Newtonsoft.Json')
$refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach($f in (Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll' -File|Sort-Object Name)) {
  $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($f.FullName))
}
foreach ($d in $dlls) {
  $lib = Join-Path $DalamudLibPath "$d.dll"
  if(!(Test-Path -LiteralPath $lib)){throw "Missing build reference: $lib"}
  $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($lib))
}
$parse=[Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default.WithLanguageVersion([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::CSharp14)
$opt=[Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$opt=$opt.WithAllowUnsafe($true).WithPlatform([Microsoft.CodeAnalysis.Platform]::X64).WithDeterministic($true).WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Enable)
$manifest=Get-Content -LiteralPath (Join-Path $root 'SlotFX.json') -Raw -Encoding utf8 | ConvertFrom-Json
$version=$manifest.AssemblyVersion
# Roslyn records the local SDK's exact versions. The CLR would then reject older
# shared assemblies before any layout check. Express the two weak host references
# at the API floor. Touch only the version words in this newly emitted SlotFX image
# (ECMA-335 II.22.5 AssemblyRef), preserving all compiled code, resources and RVA data.
function Get-PluginImage([IO.MemoryStream]$Stream,[string]$Name) {
  $image=$Stream.ToArray()
  if($Name -cne 'SlotFX'){throw "Unexpected assembly $Name"}
  $api=[int]$manifest.DalamudApiLevel
  $targets=@{Dalamud=[version]::new($api,0,0,0);FFXIVClientStructs=[version]'0.0.0.0'}
  $table=[System.Reflection.Metadata.Ecma335.TableIndex]::AssemblyRef
  foreach($verify in $false,$true){
    $reader=[System.Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($image,$false))
    try{
      $md=[System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
      $def=$md.GetAssemblyDefinition()
      if($md.GetString($def.Name) -ne $Name -or !$def.PublicKey.IsNil){throw "Unexpected image $Name"}
      $start=$reader.PEHeaders.MetadataStartOffset+[System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableMetadataOffset($md,$table)
      $stride=[System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableRowSize($md,$table)
      $seen=@{}
      $offset=$start
      foreach($handle in $md.AssemblyReferences){
        $ref=$md.GetAssemblyReference($handle)
        $key=$md.GetString($ref.Name)
        if($targets.ContainsKey($key)){
          if($seen.ContainsKey($key) -or !$ref.PublicKeyOrToken.IsNil){throw "Unexpected SDK identity $key"}
          $seen[$key]=$true
          if($key -eq 'Dalamud' -and $ref.Version.Major -ne $api){throw "Build requires Dalamud API $api references"}
          $required=$targets[$key]
          if($verify){
            if($ref.Version -ne $required){throw "Failed to set $key minimum version"}
          }else{
            $pos=$offset
            foreach($part in 'Major','Minor','Build','Revision'){
              if([BitConverter]::ToUInt16($image,$pos) -ne $ref.Version.$part){throw "Unexpected AssemblyRef version layout"}
              [BitConverter]::GetBytes([uint16]$required.$part).CopyTo($image,$pos)
              $pos+=2
            }
          }
        }
        $offset+=$stride
      }
      if($seen.Count -ne $targets.Count){throw "Missing required host references in $Name"}
    }finally{$reader.Dispose()}
  }
  return ,$image
}
$shaderSource=Get-Item -LiteralPath (Join-Path $root 'Skin.hlsl')
$shaderFiles=@(& (Join-Path $root 'compile-shaders.ps1') -DalamudLibPath $DalamudLibPath -Source $shaderSource.FullName -Destination (Join-Path $out 'shaders'))
if($shaderFiles.Count -ne 15){throw 'Missing compiled shader'}
# Keep original syntax tree names and order for deterministic builds.
function Get-SourceName([IO.FileInfo]$File) {
    'src/' + ($File.Name -creplace '^(Core|Footprints|Game|Render|Wardrobe)\.','$1/')
}
$common=@(Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Sort-Object { (Get-SourceName $_).Replace('/','\') })
function Build-PluginAssembly([string] $Name, [string] $Target, [IO.FileInfo[]] $Files) {
  $trees=[Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
  $binaryVersion=$version
  $meta="[assembly:System.Reflection.AssemblyVersion(""$binaryVersion"")][assembly:System.Reflection.AssemblyFileVersion(""$binaryVersion"")][assembly:System.Runtime.Versioning.TargetFramework("".NETCoreApp,Version=v10.0"")][assembly:System.Runtime.Versioning.SupportedOSPlatform(""windows"")]"
  $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($meta,$parse,'AssemblyInfo.cs',[Text.Encoding]::UTF8))
  foreach ($f in $Files) {
    $rp=Get-SourceName $f
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($f.FullName),$parse,$rp,[Text.Encoding]::UTF8))
  }
  $cc=[Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($Name,$trees,$refs,$opt)
  $resources=[Collections.Generic.List[Microsoft.CodeAnalysis.ResourceDescription]]::new()
  if($shaderSource) {
    foreach($file in @($shaderSource)+$shaderFiles) {
      $full=$file.FullName
      $provide=[Func[IO.Stream]]({ return [IO.File]::OpenRead($full) }.GetNewClosure())
      $resources.Add([Microsoft.CodeAnalysis.ResourceDescription]::new($file.Name,$provide,$false))
    }
  }
  $bin=[IO.MemoryStream]::new()
  $icon=$null
  $native=$null
  try{
    $icon=[IO.File]::OpenRead((Join-Path $root 'Omnia.ico'))
    $native=$cc.CreateDefaultWin32Resources($true,$true,$null,$icon)
    $result=$cc.Emit($bin,$null,$null,$native,$resources)
    $result.Diagnostics | Where-Object { $_.Severity -in @('Error','Warning') } | ForEach-Object { $_.ToString() } | Select-Object -Unique | ForEach-Object { Write-Host $_ }
    if(!$result.Success){throw "$Name compilation failed"}
    $image=Get-PluginImage $bin $Name
    if(!$CheckOnly){[IO.File]::WriteAllBytes($Target,$image)}
    Write-Host "$Name compiled $($image.Length) B"
  }finally{if($native){$native.Dispose()};if($icon){$icon.Dispose()};$bin.Dispose()}
}
$companion=Join-Path $root 'SlotFX.Depth.dll'
$license=Join-Path $root 'SlotFX.Depth.ReShade-LICENSE.md'
$loader=[IO.File]::ReadAllText((Join-Path $root 'Game.FilterDepth.cs'))
$pin=[regex]::Match($loader,'const string Digest="([0-9A-F]{64})"').Groups[1].Value
if(!$pin -or (Get-FileHash -LiteralPath $companion).Hash -ne $pin){throw 'Depth companion does not match the managed loader'}
if((Get-FileHash -LiteralPath $license).Hash -ne '237DED5B8344F820113EFAB1E65E91E1F159D9202C5B4856606A0590D3FFDAB0'){throw 'Depth companion license mismatch'}
Build-PluginAssembly 'SlotFX' (Join-Path $dist 'SlotFX.dll') $common
if(!$CheckOnly){
  Copy-Item -LiteralPath (Join-Path $root 'SlotFX.json') -Destination $dist -Force
  Copy-Item -LiteralPath $companion,$license -Destination $dist -Force
}
