# Backend Mode: Play in Another Frontend

In backend mode (`--backend`) Genie runs behind another frontend, such as **Saga**, instead of showing its own window. You play and type in that frontend; your Genie scripts, triggers, aliases, `#goto`, maps and plugins keep working. Genie sits between the frontend and the game, the way Lich does.

> **Not the Lich proxy.** [Lich proxy (Genie 4 style)](Lich-5-Integration) and `--mode=proxy` are about how Genie *reaches the game*: through Lich. Backend mode is about where you *see and play* it. You don't need Lich for backend mode, but you can [use both](#with-lich-as-well).

## Set it up

1. **Save a profile in Genie.** Start Genie normally, open **File ▸ Connect…**, and save a profile for the character *with its password*. Then close Genie.
2. **Start Genie with `--backend`.** For example, make a shortcut to:

   ```
   Genie5.exe --backend --profile=NAME
   ```

   (`Genie5` on macOS and Linux.) No window opens. Genie waits for a frontend on `127.0.0.1`, port **8010**. Use `--backend=PORT` for another port, one port for each character.
3. **Attach the frontend** to host `127.0.0.1`, port `8010`. Use its option for attaching to a Lich that is already running: Genie looks the same to it. Genie logs your character in at that moment, not before.

### Saga

- Turn on **Menu ▸ Session ▸ Allow Login with Lich** once.
- On the **Connect** tab choose **Via Lich**, open **Advanced: attach to a running Lich**, enter host `127.0.0.1`, port `8010` and **DragonRealms**, and press **Attach to Lich**. It asks for no account or password.
- **Free the `.` key.** Saga uses `.name` for its own scripts and answers `[no script alias: .name]` for yours. Open **Menu ▸ Automation ▸ Scripts**, press **New**, and in **Run from command line** change `.` to another character, such as `~`. After that `.name` starts your Genie script.

## What you see

- The game's text is passed on unchanged. Genie's own **gags, substitutes, shunts and highlights don't change it**; use the frontend's own. Triggers and scripts see every line as usual.
- `echo` / `#echo`, script messages, links (`#link`, `{text:command}`) and named windows (`#echo >Window`, `#window`, `#clear`) appear in the frontend. `#echo` colours don't. Genie's own panels (Experience, Mapper, …) don't either.
- Sounds and text-to-speech play from Genie.
- Everything typed in the frontend goes through Genie's command line: aliases, `;` between commands, `.script` and `#commands`. The settings that only a typed line may change (`#config lichpath` and a few others) are refused, because Genie can't tell your typing from the frontend's own scripts. Change those in Genie's window.
- Commands that open a Genie window, such as `#config` with nothing after it, say so instead.

## When the frontend closes

Genie plays only while a frontend is attached ([Policy Compliance](Policy-Compliance)):

| Nobody attached for | What Genie does |
|---|---|
| from the first moment | Sends nothing to the game. Running scripts and walks stop where they are; no script can start. |
| up to 30 seconds | If a frontend attaches again, they go on. |
| more than 30 seconds | Scripts stay paused, walks are cancelled and queued commands are dropped. When you come back, `#resumeall` continues the scripts. |
| 10 minutes | Quits the game and closes. |

Genie also closes when the game session ends (`quit`, or a lost connection). It never reconnects by itself. Start it again to play on.

## With Lich as well

`--backend` works with every kind of profile, so a profile that connects [through Lich](Lich-5-Integration) gives you frontend → Genie → Lich → game. `;` separates commands in Genie, so use `,` for Lich commands. Don't give Genie and Lich the same port.

## If it doesn't work

| You see | Do this |
|---|---|
| `--backend needs --profile=NAME …` or `… has no saved password` | Save the profile with its password in Genie's Connect dialog. |
| `Port 8010 on this computer is already in use …` | Another `--backend` is still running, or something else has the port. Use `--backend=PORT`. |
| The frontend can't attach | Start Genie first. It gives up if nobody attaches within 10 minutes. |
| `[backend] Another frontend is already attached to this Genie.` | One frontend at a time. |
| `✖ Connection failed: …` | Type `#connect NAME` to try again, or `quit` to close Genie. |

Start Genie from a terminal to see what it is doing; its messages appear there while no frontend is attached. Any program on your computer can attach to the port, as with Lich, and nothing outside it can.
