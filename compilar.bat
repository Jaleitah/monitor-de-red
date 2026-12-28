@echo off
rem Genera DiagnosticoRed.exe con el compilador que ya incluye Windows.
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /codepage:65001 /optimize+ /platform:x64 /target:winexe /out:DiagnosticoRed.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll agente\*.cs
if errorlevel 1 (
  echo No se pudo compilar. Si la aplicacion esta abierta, cierrala e intentalo de nuevo.
  exit /b 1
)
echo Listo: DiagnosticoRed.exe
