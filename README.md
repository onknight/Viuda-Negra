![Viuda Negra, the Hugging Face Model Catcher](pictures/banner.jpg)

# Viuda Negra

The Hugging Face Model Catcher, by Onknight Studios. It stands on its own, and the models it catches work in the program of your choice, such as ComfyUI, SwarmUI or [Mantis](https://github.com/onknight/Mantis).

**Version 0.6.1: catching.** It scans your PC, finds your models folder, lets you browse or search Hugging Face, and marks every model file:

- **Green, solid thread:** fits your card
- **Yellow, stretched thread:** spills into RAM, runs slower
- **Blue, two hooked threads:** an add-on, such as a LoRA or adapter, that needs another model to run
- **Red, snapped thread:** won't run on this hardware

The threads are estimates from file size, your VRAM and RAM, and the file format.

**Catch everything it needs** works out the whole set for a model (main model, text encoder, VAE and extras) and catches it together.

For video models it also suggests settings to start with on your card: size, frames, steps, and whether to turn on tiled decoding. They start small on purpose, because the last step can need far more memory than the model does.

![The set of files for Wan 2.2, with suggested video settings](pictures/video-settings.png)

Press **Catch** to download a file into the right folder: diffusion models, checkpoints, text encoders, VAE or LoRAs. It shows you the folder first and lets you change it. **Pause** keeps what you have so far and **Carry on** picks up from there. If you close the app while something is paused, catch it again and it carries on too. It never replaces a file you already have, and it checks that each file arrived whole. Models split into several parts can't be caught yet.

Each caught model also gets a cover picture (`.preview.png`) and a description (`.json`) beside it, which Mantis, SwarmUI and other programs can show. If a main model is in the wrong folder, one press of **Put it in place** moves it. An extra copy is set aside in a `Viuda Negra set aside` folder next to your models folder. Nothing is deleted.

It looks for models folders on the drive Viuda Negra is on, then on the other drives if there's nothing there. If it finds several, choose one from the drop-down.

## Run it

Windows: download the newest zip from the [Releases page](https://github.com/onknight/Viuda-Negra/releases) and extract it. Then double-click `launch.bat`. It needs the [.NET SDK](https://dotnet.microsoft.com/download), version 8 or newer.

Linux: `dotnet run -c Release`

The page opens in your default browser at http://localhost:7820. Close the page and the black window closes too. If something is still being caught, it finishes first. To use another port, set `VIUDA_PORT`.

Your hardware details stay on your PC. Only your searches go to Hugging Face.

## What has been tested

It has been run on Windows 11 with an AMD Radeon RX 7800 XT. Nvidia and Intel cards, and Linux, still need testers. If something looks wrong, open an issue and paste in the text from **Copy report**, which is under **Your rig**.

## The rules folder

These can be edited without changing code:

- `model-types.json`: what each model type searches for, and how much VRAM to leave free while it works
- `format-rules.json`: which file formats run on which cards
- `model-folders.json`: the folder names it knows
- `kits.json`: which text encoder, VAE and extras go with well-known models
- `video-settings.json`: the video settings it suggests for each size of card
- `base-models.json`: works out which model an add-on is for when its page doesn't say
- `card-families.json`: card names and their families

## Licence

Copyright (C) 2026 Onknight Studios.

Viuda Negra is free software under the GNU General Public License, version 3 or (at your option) any later version. You can use it, share it and change it. If you give out a changed version, it has to stay open under the same licence. It comes with no warranty. The full text is in [LICENSE](LICENSE).

The models you catch have their own licences, which are shown on their Hugging Face pages.

## Helping out

Bug reports, test results and ideas are very welcome. Please open an issue. We aren't taking code from other people for now.
