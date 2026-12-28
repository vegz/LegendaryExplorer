# LE1 Wiki Conversation Importer

Builds Mass Effect 1 Legendary Edition conversations from Mass Effect Wiki cut-content pages
(for example *Mass Effect Cut Content/Global Plot 1 - Noveria Voicelines*).

For each conversation on the page it makes `<conv>_D` (BioConversation, TLKs, TlkSet) and `<conv>_N`
(FaceFX sets, SoundNodeWaves/SoundCues linked to the bank's .icb/.isb, Node_Data_Sequence) in one new package,
ready to copy into your mod.

## You need
- The banks' `.icb` and `.isb` files in one folder, if you have them. Without them the conversations are built silent
  (no sound linked; each node stays up about as long as it takes to read the line).
- The lines come built in: every LE1 line (from the ME Lines sheet) ships with the app, so there is nothing to pick.
- Mass Effect Legendary Edition installed (found automatically; needed for Node_Data_Sequence).

## Use
1. Paste the wiki page URL, or several URLs one per line (or the markup from the edit boxes). **Preview** shows what it read.
   Sections with the same conversation name on different pages end up in the same conversation, each as its own start node.
2. Pick the audio folder and where to save, then **Build**.
3. Read the report (also saved as `<output>.report.txt` next to the package); TODO lines need setting by hand.

The `.isb` files still have to ship in your mod's `Content` folder: the package only holds the bank index.

## Build
`dotnet publish WikiConversationImporter -c Release` and zip the `publish` folder. Needs the .NET 10 Desktop Runtime.
