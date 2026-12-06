@echo off
setlocal
set "COMPILER=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%COMPILER%" (
  echo C# compiler for .NET Framework 4 was not found.
  exit /b 1
)
"%COMPILER%" /nologo /target:exe /platform:x64 /optimize+ /utf8output /reference:System.Web.Extensions.dll /out:"%~dp0..\AgyUsagePatcher.exe" "%~dp0Program.cs"
exit /b %ERRORLEVEL%
