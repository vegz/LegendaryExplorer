# Dialogue Editor

Legendary Explorer's Dialogue Editor as its own app (`DialogueEditor.exe`), including the
"Build LE1 conversations from wiki" tool in its Tools menu.

## Run
Double-click `DialogueEditor.exe`, or drop a `.pcc` on it to open that file. It runs separately from Legendary Explorer,
so both can be open at once. It shares Legendary Explorer's settings (game paths, theme).

Needs the .NET 10 Desktop Runtime (x64) and the games installed as usual.

## Build / ship
```
dotnet publish DialogueEditorApp\DialogueEditorApp.csproj -c Release -r win-x64 --self-contained false
```
Zip the `publish` folder (`DialogueEditorApp\bin\x64\Release\net10.0-windows\win-x64\publish\`), all of it:
the Dialogue Editor is built on Legendary Explorer, so its DLLs come along.
