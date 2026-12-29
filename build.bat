@echo off
setlocal
set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [ERREUR] Compilateur csc.exe introuvable : %CSC%
    exit /b 1
)
if not exist "dist" mkdir "dist"

set ICON_ARG=
if exist "scrubby.ico" set ICON_ARG=/win32icon:scrubby.ico

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu %ICON_ARG% ^
  /out:"dist\LoLLiveTracker.exe" ^
  /r:System.dll ^
  /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll ^
  /r:System.Web.Extensions.dll ^
  Program.cs

if errorlevel 1 (
    echo [ERREUR] Echec de compilation.
    exit /b 1
)

for %%F in ("dist\LoLLiveTracker.exe") do echo [OK] Compile : dist\LoLLiveTracker.exe (%%~zF octets)
certutil -hashfile "dist\LoLLiveTracker.exe" SHA256
endlocal
