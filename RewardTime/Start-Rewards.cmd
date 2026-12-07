@echo off
setlocal
py -3 "%~dp0server.py" --anki-auto %*
if errorlevel 1 pause
