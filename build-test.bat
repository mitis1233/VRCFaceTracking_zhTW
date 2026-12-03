@echo off
rem ==== Compile (Rust) + run tests + verify native ABI. Dev build, no publish. ====
rem Extra options pass through, e.g.:  build-test.bat -Clean
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-rust.ps1" %*
echo.
pause
