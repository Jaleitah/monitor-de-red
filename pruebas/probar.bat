@echo off
rem Comprueba el detector de caidas con cortes simulados. No usa la red.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /out:"%TEMP%\PruebasDetector.exe" PruebasDetector.cs ..\agente\Detector.cs
if errorlevel 1 exit /b 1
"%TEMP%\PruebasDetector.exe"
