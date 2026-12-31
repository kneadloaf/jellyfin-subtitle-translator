# Context-Aware Subtitle Translator for Jellyfin

English | [繁體中文](README.zh-Hant.md)

A self-contained **Jellyfin 12.1.x (`.NET 10`)** server plugin for drama-grade, dialect- and language-agnostic LLM subtitle translation. It translates with episode-level story context, SDH/CC speaker and emotion cues, and per-series glossaries, then delivers translated subtitles as **native virtual tracks** across every Jellyfin client (Web, iOS, Swiftfin, Android TV) without modifying your media folders.

## Features

- **Two-pass context-aware translation (tool-free, any OpenAI-compatible LLM):**
  - **Pass 1 (Story Bible & Glossary):** Combines Jellyfin metadata, Wikidata/Wikipedia cast lookup, optional TMDb credits, and sampled script lines to build episode tone notes and a series glossary (characters, short-name/nickname aliases, places, organizations, and recurring family/clan terms).
  - **Pass 2 (Overlapping scene windows):** Translates 40–60 cue scene windows sequentially with prior translated lines and upcoming source lookahead, deterministic 1-to-1 cue alignment checks, smaller-chunk adaptive retries, and per-window checkpoints for seamless resume.
- **Canonical tokenized templates & instant re-materialization:**
  - Stores translations with typed entity placeholders (`{{char:...}}`, `{{place:...}}`, `{{org:...}}`, `{{term:...}}`) under Jellyfin's plugin data directory.
  - Editing any glossary entry or regional term immediately updates all matching virtual tracks in milliseconds with zero LLM calls, and enables zero-cost bilingual (Target + Source) tracks.
  - Automatically re-syncs cue timestamps at zero LLM cost whenever an external source `.srt` is updated on disk (for example, after Bazarr `subsync`, `ffsubsync`, or `alass`).
- **Dialect- and language-agnostic profiles:**
  - Built-in dialect & regional preset catalog covering Hong Kong Written Traditional (`zh-HK`), Taiwan Written Traditional (`zh-TW`), Malaysian/Singaporean Chinese (`zh-MY`), Mainland Simplified (`zh-CN`), Hong Kong Spoken Cantonese (`yue-HK`), Colloquial Taiwanese (`zh-TW`), English (`en-US`, `en-GB`), Spanish (`es-ES`, `es-MX`, Rioplatense *voseo* `es-AR`), Portuguese (`pt-BR`, `pt-PT`), French (`fr-FR`, Québécois `fr-CA`), German (`de-DE`, `de-AT`), Japanese (`ja-JP`), and Korean (`ko-KR`).
  - Optional chained OpenCC script normalization (`opencc:s2t+t2hk`, `opencc:s2t+t2twp`, `opencc:t2s`) and a global Regional Term Table.
- **Flexible model & reasoning controls:**
  - 3-tier override cascade (`Built-in Default → Global → Per-Profile`) for endpoints, separate Pass 1 / Pass 2 models, per-pass thinking levels (`default`, `off`, `minimal`, `low`, `medium`, `high`, `max`), temperature, context budgets, and system prompts.
  - Active-provider token counter (auto-clears when switching endpoints) and opt-in daily-rotated verbatim LLM debug JSONL logging under Jellyfin's cache directory.
- **Clean coexistence & phone-first Dashboard UI:**
  - Uses contiguous, array-aligned virtual stream indices (`MediaStreams[index] == stream`) and outer ordered MVC filtering (`Order = -100`) for reliable playback across Jellyfin Web, Jellyfin iOS, Swiftfin, and Android TV while coexisting cleanly alongside `jellyfin-opencc`.
  - Managed entirely inside Jellyfin's Dashboard with prefilled selectors, live `/models` discovery, structured glossary/alias/term editors, searchable cue preview, and one-click `.srt` sidecar export.

## Requirements

- **Jellyfin Server:** `12.1.x` (`.NET 10`)
- **LLM endpoint:** Any OpenAI-compatible `/v1/chat/completions` endpoint (cloud API such as Z.ai GLM, OpenAI, OpenRouter, LiteLLM, or local Ollama / LM Studio / llama.cpp / vLLM)
- **Build SDK (optional):** `.NET 10 SDK` (only needed if building from source)

## Installation

### Option A: Jellyfin Plugin Repository (recommended, one-click updates)

1. In Jellyfin, open **Dashboard → Plugins → Manage Repositories** (or **Repositories**).
2. Add a new repository with the URL:

```text
https://raw.githubusercontent.com/kneadloaf/jellyfin-subtitle-translator/master/manifest.json
```

3. Open **Catalog**, find **Context-Aware Subtitle Translator**, click **Install**, and restart Jellyfin.

### Option B: Install from GitHub Release ZIP

1. Download the latest `jellyfin-subtitle-translator_<version>.zip` archive from the [GitHub Releases](https://github.com/kneadloaf/jellyfin-subtitle-translator/releases/latest) page.
2. Create a plugin folder inside your Jellyfin data directory, e.g. `<JellyfinData>/plugins/Context-Aware Subtitle Translator_<version>/`, and extract all three DLLs from the ZIP into it:
   - `Jellyfin.Plugin.SubtitleTranslator.dll`
   - `OpenccNetLib.dll`
   - `ZstdSharp.dll`
3. Restart Jellyfin and verify **Context-Aware Subtitle Translator** shows as **Active** under **Dashboard → Plugins**.

### Option C: Build from source

```bash
dotnet restore Jellyfin.Plugin.SubtitleTranslator.sln
dotnet build Jellyfin.Plugin.SubtitleTranslator.sln -c Release
dotnet test Jellyfin.Plugin.SubtitleTranslator.sln -c Release
```

Copy `Jellyfin.Plugin.SubtitleTranslator.dll`, `OpenccNetLib.dll`, and `ZstdSharp.dll` from `src/Jellyfin.Plugin.SubtitleTranslator/bin/Release/net10.0/` into `<JellyfinData>/plugins/Context-Aware Subtitle Translator_<version>/` and restart Jellyfin.

## Quick start

1. Open **Dashboard → Plugins → Context-Aware Subtitle Translator**.
2. In **Settings → LLM endpoint & models**, choose a provider preset (or enter your Base URL and API key), tap **Fetch models from endpoint**, select your Pass 1 and Pass 2 models, pick thinking levels (e.g. `Medium`), and tap **Test LLM connection** → **Save settings**.
3. In **Profiles & terms**, enable or customize your target profiles (and optional regional term overrides).
4. In **Queue & translate**, search for a movie, series, or episode and tap **Translate** (or opt libraries/tags into automatic translation in **Settings**).
5. Once finished, select the new virtual track (e.g. `繁體中文 (香港) (LLM)`) in any Jellyfin player.

## Project documentation

- [DESIGN.md](DESIGN.md) — Translation architecture, target profiles, metadata waterfall, and phone-first UI rules.
- [ARCHITECTURE.md](ARCHITECTURE.md) — System components, storage layout, code map, and playback/translation flows.
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — Bundled third-party library licenses (`OpenccNetLib`, OpenCC dictionaries, `ZstdSharp.Port`).
- [AGENTS.md](AGENTS.md) — Build/test commands and contributor rules for coding agents.

## License

MIT License — see [LICENSE](LICENSE). Bundled third-party library licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
