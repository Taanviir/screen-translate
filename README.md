# Screen Translate

A Windows tray app that takes a snip of your screen and draws the translation over the original text.

| Before | After |
|---|---|
| ![A Japanese page for a small inn](images/before.png) | ![The same page with English drawn over the Japanese](images/after.png) |

It works on subtitles too:

![An English subtitle drawn over a Japanese one](images/subtitles.png)

These are sample pictures run through the app with the local model.

## Download

1. Download the `setup.exe` from the [latest release](https://github.com/Taanviir/screen-translate/releases/latest) and run it. It doesn't need admin rights.
2. Windows may warn you because the app isn't signed. Choose "More info", then "Run anyway".
3. The first start downloads about 1.5 GB of models to `%LOCALAPPDATA%\ScreenTranslate`.

It needs 64-bit Windows 10 version 2004 or later. You don't need to install .NET. To run it without installing, use the zip instead.

Uninstalling asks whether to delete the models and settings too.

## Use

Press `Win+Shift+X` or double-click the tray icon. The screen freezes, like in the Snipping Tool. Click a window to translate all of it, or drag out an area. The text being translated is marked in blue, and a note beside the area says what the app is doing. When it is done, that note turns into three buttons: Copy, Original and Close. Esc or a click outside the area also closes it.

These shortcuts work too:

- `Ctrl+Alt+C` copies the translation under your mouse. If the mouse isn't on one, it copies all of them, like the button.
- Hold `Ctrl+Alt+O` to see the original.

Right-click the tray icon to switch languages or open the settings. The language lists show the ones you used last and a few common ones; "More languages…" opens the settings, where you can also change the translator and the shortcuts.

<img src="images/settings.png" alt="The settings window" width="420">

## Build

This works from WSL or Windows with the .NET 10 SDK:

```bash
dotnet publish src -c Release -o dist
```

Copy the whole `dist` folder to a Windows drive and run `ScreenTranslate.exe`.

`installer/build.sh` makes the release zip and the installer. It runs in WSL and needs a folder with [Inno Setup](https://jrsoftware.org/isinfo.php) on a Windows drive.

## Translators

| | Runs | Cost |
|---|---|---|
| Hy-MT3 1.8B, the default | On your PC, offline | Free |
| DeepL | In the cloud, needs an API key | First 1,000,000 characters free, once |
| Google Cloud Translation | In the cloud, needs an API key and a payment card | First 500,000 characters a month free |

With DeepL or Google, the text on your screen leaves your PC. Windows encrypts the saved keys for your user account. "Test" in the settings translates one word to check the key, and with DeepL shows how many characters are left.

When the cloud service fails, is offline or has no characters left, the app says so and uses the local model instead, if you have downloaded it. It tries the cloud service again after a minute.

The app remembers translations, so text it has seen before shows at once and isn't sent again. They are in `%LOCALAPPDATA%\ScreenTranslate\translations.dat`, encrypted for your Windows account. To forget them, exit the app and delete that file.

## Limits

- It can read the languages under "Translate from". It can translate into more, such as Hebrew, Bengali and Khmer, because the OCR has no model for those scripts.
- Tell it which languages you read, under "Look for" in the settings. With only Arabic and Chinese chosen, the first read of an Arabic page took 1.3 to 3.5 seconds. With any language allowed it took 5 to 9.
- On an Intel Core Ultra 7 255H, the local model took 5 to 6 seconds to translate a screen with 20 pieces of text. The text nearest your mouse comes first. The model loads in 3 to 4 seconds, but the very first load took 45.
- Text from browsers, menus, dialogs and File Explorer is exact and fast. Text in pictures, videos, games and apps that don't share it, such as WeCom, has to be read from the screen, which is slower and makes mistakes. The first translation after a browser starts is slower too, because the browser only starts sharing its text when asked.
- With DeepL and 0.8 seconds of dragging, snips of made-up Chinese and Arabic app windows with 14 to 18 texts were mostly translated 0.4 to 1 second after letting go. A click on a whole window with about 60 showed the first after 0.3 to 0.9 seconds and all of them after 1 to 3. A busy PC takes longer. That was with only Arabic and Chinese chosen; any language takes several times as long for Arabic.
- Reading runs on the CPU. The app remembers lines it has read, so snipping the same window again is quicker.
- Menu items and buttons near each other are translated together, because a word like "Beenden" means little alone. A single word with nothing beside it can still come out wrong.
- The app keeps its reading models loaded so that snips start at once. It uses about 220 MB of memory while it waits and 350 to 550 MB after reading. The local model takes another 2.7 GB until it unloads.
- Arabic numbers written as ٠ to ٩ can still be misread. On a test page with 64 of them, 55 were right.
- Text already in your target language stays as it is.
- Protected video and some exclusive fullscreen games capture as black, so there is nothing to read.

## How it works

1. `Native.cs` captures the monitor and `RegionPicker.cs` shows the frozen picture to choose an area on.
2. `Ocr.cs` finds the lines of text. `ScreenText.cs` asks the app on the screen for the exact text of each line, the way a screen reader does. `Labels.cs` does the same for the menus, buttons and lists of ordinary Windows apps. PP-OCR models on the CPU read the lines that no app answers for. Both happen at once, and an app that is slow to answer is not waited for. `Digits.cs` checks Arabic numbers against the digits in the Windows fonts.
3. Reading starts as soon as you press the shortcut, while you are still dragging (`EarlyReading.cs`).
4. `Layout.cs` joins wrapped lines into paragraphs and keeps menu and list items apart.
5. `LanguageFilter.cs` drops text that is already in the target language. `MixedText.cs` keeps English text with Chinese or Arabic words in it.
6. `Translators.cs` translates each paragraph on its own and each group of menu items as one list. The cloud services get a whole page at once, because many small requests are slower and hit their limits. The local model runs in a private llama.cpp server that stops 10 minutes after the last use.
7. `Patches.cs` finds the colours of the text and how much room its card or button has. `PatchLayout.cs` gives lists, columns and menus one text size, and `Overlay.cs` draws the translations.

To test without a snip, run it on a picture. It writes the picture and a log with timings:

```bash
ScreenTranslate.exe --image in.png --out out.png --from ja --to en
```

`--from ar,zh` looks for just those languages.

Errors go to `%LOCALAPPDATA%\ScreenTranslate\errors.log`. The log never contains text from your screen.

## License

The code is [MIT](LICENSE). The other parts keep their own licenses:

- The DLLs in `src/vcruntime` are Microsoft's Visual C++ runtime, under Microsoft's terms. They ship with the app so nobody has to install it.
- The app downloads [Hy-MT3](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF), the PP-OCR models from [RapidOCR](https://github.com/RapidAI/RapidOCR) and [llama.cpp](https://github.com/ggml-org/llama.cpp) on first start. They aren't in this repo.
