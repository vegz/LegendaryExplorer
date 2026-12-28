@echo off
rem Opens only the Dialogue Editor (no Legendary Explorer main window). Drop a .pcc on this file to open it.
start "" "%~dp0LegendaryExplorer.exe" --dialogue-editor %*
