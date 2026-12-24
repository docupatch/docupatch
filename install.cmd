@echo off
rem Double-click to publish DocuPatch to %LOCALAPPDATA%\DocuPatch (the installed MCP server).
rem Close chats using DocuPatch first; the script refuses while the DLL is in use.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install-dev.ps1"
if errorlevel 1 (
    echo.
    echo Install did not complete. See the message above.
) else (
    echo.
    echo Install complete. New chats will use the updated DocuPatch.
)
echo.
pause
