# Screen Translate

A Windows tray app that translates the text on your screen and draws the translation over the original. It keeps up as the screen changes.

- `Ctrl+Alt+T` translates the monitor your mouse is on.
- `Ctrl+Alt+R` lets you drag out an area to translate. Esc cancels.
- Press either one again to stop.

You can click through the translations as if they weren't there. To change the languages, the translator or the shortcuts, double-click the tray icon.

It needs Windows 10 version 2004 or later.

## Build and run

This works from WSL or Windows with the .NET 10 SDK:

```bash
dotnet publish -c Release -o dist
```

Copy the whole `dist` folder to a Windows drive and run `ScreenTranslate.exe`. You don't need to install .NET or the Visual C++ runtime. The first start downloads about 1.5 GB of models to `%LOCALAPPDATA%\ScreenTranslate`.

## Translators

| | Runs | Cost |
|---|---|---|
| Hy-MT3 1.8B, the default | On your PC, offline | Free |
| DeepL | In the cloud, needs an API key | Free up to 500,000 characters a month |
| Google Cloud Translation | In the cloud, needs an API key | About 500,000 characters a month free |

With DeepL or Google, the text on your screen leaves your PC. Windows encrypts the saved keys for your user account.

## Limits

- It can read the languages under "Translate from". It can translate into more, such as Hebrew, Bengali and Khmer, because the OCR has no model for those scripts.
- Pick the source language if you know it. A full page of Russian takes about 2 seconds to read that way, and 3 to 5 seconds with automatic detection.
- On an Intel Core Ultra 7 255H, the local model took 5 to 6 seconds to translate a screen with 20 pieces of text. They appear one by one. After that, a changed line takes about half a second. The model loads in 3 to 4 seconds, but the very first load took 45.
- Reading uses several CPU cores while text on the screen keeps changing. Translating an area instead of the whole screen uses much less.
- Text already in your target language stays as it is.
- Protected video and some exclusive fullscreen games capture as black, so there is nothing to read.
- Screenshots and screen sharing don't show the translations, because the app hides its overlay from every capture, including its own.

## How it works

1. `Native.cs` captures the area and `Frame.cs` finds the tiles that changed.
2. `Ocr.cs` reads those tiles with PP-OCR models on the CPU.
3. `Layout.cs` joins wrapped lines into paragraphs and keeps menu items apart.
4. `LanguageFilter.cs` drops text that is already in the target language.
5. `Translators.cs` translates each block. The local model runs in a private llama.cpp server that stops 10 minutes after the last use.
6. `Overlay.cs` draws each translation in the colours of the text it covers.

To test without the overlay, run it on a picture. It writes the picture and a log with timings:

```bash
ScreenTranslate.exe --image in.png --out out.png --from ja --to en
```

Errors go to `%LOCALAPPDATA%\ScreenTranslate\errors.log`. The log never contains text from your screen.
