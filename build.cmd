@echo off
rem Builds TopSticky.exe with the C# compiler included in Windows.
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /win32manifest:"%~dp0app.manifest" /r:System.Web.Extensions.dll /out:"%~dp0TopSticky.exe" "%~dp0TopSticky.cs"
