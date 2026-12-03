@echo off
rem ==== Optimized RELEASE: no tests, quiet output, no .pdb, publish to publish\release ====
rem Extra options pass through, e.g.:  build-release.bat -Clean
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-rust.ps1" -Release %*
echo.
pause
