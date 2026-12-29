# PZA Sandbox

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/V1V52D7I3O)

| Version | 0.9.0 (2026-12-29), test build |
|---|---|
| For | Kenshi on Windows 10 or 11 |
| Author, licence | PZA, GPLv3 or later |

Watch Kenshi's fighters without starting the game. Pick a race, an outfit, a weapon and an animation, from the game or from your own mods, and see it move.

![Two fighters in PZA Sandbox](media/window.jpg)

## What it does
- **Your mods, read from your load order.** Every clip, outfit, weapon and piece of armour says whether it is vanilla or which mod it comes from.
- **Two fighters.** They trade blows with the attacks and guards their weapons have.
- **Drag and drop.** Put clips on a timeline for each fighter.
- **Hits and ragdolls.** Click a body part to hit it, or knock the fighter out.
- **Walk the fighter.** Steer with the keys over slopes, stairs, low drops and ledges.
- **Title-screen places.** Stand people and creatures in a scene, choose several at once, move, turn, delete and undo.
- **Reset all.** One button puts everything back to how it was on the first start.
- **Your own clips.** Add a folder with `.skeleton` files, and new ones show up as you export them.
- **Moving cloth and hair**, if you have [LEAF for Meitou](https://github.com/PZA-Mods/LEAFMeitou) installed.

It only reads your Kenshi files and changes nothing in them.

## Start
1. Install Microsoft's free [.NET 11 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/11.0).
2. Get the zip from [Releases](https://github.com/PZA-Mods/PZASandbox/releases) and unpack the whole folder.
3. Run `PZASandbox.exe`. Windows may warn about an unknown program, because it is not signed.

If Kenshi is not found by itself, the program asks for its folder. F1 shows the help.

**Updates:** at the start it asks GitHub for a newer version. If there is one, an orange Update button shows at the top right. One click fetches it, puts it in place and restarts. Nothing about you or your PC is sent.

## Good to know
- This is an early test build. So far it has only been tried on the author's PC.
- It is a preview: the fight follows its own simple rules, and the game may look different.
- The first start can take a while with many mods, and it can use a few GB of memory.

Found a problem? Open an issue with your Windows version, your graphics card and the message you saw.

## Source
`PZASandbox` is the program, `ActiveRagdoll` the hit and ragdoll physics, `Motion` the shared movement rules (landing, stumbles, balance, foot placement). How to build: [BUILD.md](BUILD.md).

It is built on [Meitou](https://github.com/VlcekM/MeitouClient) 0.44.0 (GPLv3), which reads and animates the game's files. Other credits: [NOTICES.txt](NOTICES.txt) and [ActiveRagdoll/NOTICE.md](ActiveRagdoll/NOTICE.md).

Kenshi belongs to Lo-Fi Games. This is a fan project, and no game or mod files are included.
