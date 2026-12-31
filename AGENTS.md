# Jellyfin Context-Aware LLM Subtitle Translator

A dialect- and language-agnostic Jellyfin 12.1.x server plugin for drama-grade, context-aware LLM subtitle translation via virtual tracks and canonical tokenized templates.

## Project documents

- [DESIGN.md](DESIGN.md): dialect-agnostic translation architecture, user decisions, target profiles, metadata waterfall, and phone-first Dashboard UI rules.
- [ARCHITECTURE.md](ARCHITECTURE.md): system components, storage layout, code map, virtual-track coexistence with `jellyfin-opencc`, and translation/playback flows.
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md): bundled third-party library licenses (`OpenccNetLib`, OpenCC dictionaries, `ZstdSharp.Port`).

## Build and test

Requires the .NET 10 SDK.

```bash
dotnet restore Jellyfin.Plugin.SubtitleTranslator.sln
dotnet build Jellyfin.Plugin.SubtitleTranslator.sln -c Release
dotnet test Jellyfin.Plugin.SubtitleTranslator.sln -c Release
```

## Rules for changes

- Keep `Jellyfin.Controller` and `Jellyfin.Model` with `<ExcludeAssets>runtime</ExcludeAssets>` in `src/Jellyfin.Plugin.SubtitleTranslator/Jellyfin.Plugin.SubtitleTranslator.csproj` so server host assemblies are never bundled into the plugin folder.
- Keep the plugin self-contained with zero third-party plugin dependencies or `jellyfin-web` DOM injection hacks.
- Do not write translated subtitle files into media folders automatically; store glossaries, canonical IRs, checkpoints, and queue state under Jellyfin's plugin data directory (`IApplicationPaths.DataPath`) and materialized caches under `IApplicationPaths.CachePath`. Only write a sidecar `.srt` when the user explicitly triggers the Export action.
- Preserve outer MVC filter ordering (`Order = -100`), contiguous array-aligned virtual stream indexing (`MediaStreams[stream.Index] == stream`), and per-item assigned index routing (with legacy `10000+` fallback) so this plugin works cleanly in `jellyfin-web` / Jellyfin iOS and coexists with `jellyfin-opencc`.
- Update `DESIGN.md`, `ARCHITECTURE.md`, or `THIRD_PARTY_NOTICES.md` in the same change whenever behavior, structure, or bundled material changes.
