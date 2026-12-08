$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$ref = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
& $csc -nologo -target:winexe -platform:anycpu -optimize+ -unsafe -out:ImeCaretIndicator.exe `
  -r:System.dll -r:System.Drawing.dll -r:System.Windows.Forms.dll -r:Accessibility.dll -r:System.Xaml.dll `
  -r:"$ref\WindowsBase.dll" -r:"$ref\PresentationCore.dll" -r:"$ref\PresentationFramework.dll" `
  -r:"$ref\UIAutomationClient.dll" -r:"$ref\UIAutomationTypes.dll" ImeCaretIndicator.cs
