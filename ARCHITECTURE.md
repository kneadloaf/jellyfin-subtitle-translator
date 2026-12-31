# Architecture

## Overview

`Jellyfin.Plugin.SubtitleTranslator` is a self-contained Jellyfin 12.1.x (`.NET 10`) server plugin for context-aware, dialect-agnostic LLM subtitle translation. All subtitle parsing, metadata lookup, validation, checkpointing, and final rendering run deterministically in C# so any OpenAI-compatible LLM (local Ollama/LM Studio/llama.cpp/vLLM or cloud APIs) can translate without tool-calling.

## Why virtual tracks + canonical IR

1. **Client-universal delivery:** Native TV and mobile Jellyfin clients (Swiftfin, Android TV, Jellyfin Mobile) do not run server-injected JavaScript, but every client supports Jellyfin's native subtitle picker. Intercepting `PlaybackInfo`, `BaseItemDto`, and `SubtitleController.GetSubtitle` / `GetSubtitleWithTicks` lets translated tracks appear in every client without touching media folders.
2. **Instant glossary re-materialization:** Pass 2 stores a canonical intermediate representation (`*.ir.json`) with typed entity placeholders (`{{char:...}}`, `{{place:...}}`, `{{org:...}}`, `{{term:...}}`) alongside source cue text and formatting metadata. Editing a series glossary entry or regional term immediately re-renders subtitles in milliseconds with zero LLM calls, and supports zero-cost bilingual (Target + Source) output.
3. **Coexistence with `jellyfin-opencc` and `jellyfin-web` / Jellyfin iOS compatibility:** `TranslatorPlaybackActionFilter` registers as an outer MVC filter (`Order = -100`, wrapping `jellyfin-opencc` at `Order = 0/50`). On outgoing `PlaybackInfo` and `BaseItemDto` responses, `jellyfin-opencc` appends its virtual tracks first without ever seeing LLM tracks, and `VirtualSubtitleService` then appends contiguous, array-aligned virtual indices (`MediaStreams[stream.Index] == stream`) immediately after—ensuring `jellyfin-web` and Jellyfin iOS (which index `mediaSource.MediaStreams[DefaultSubtitleStreamIndex]` directly by array position) select and render translated tracks reliably. Per-item assigned index maps let incoming subtitle/playback requests route unambiguously to this plugin while passing real and OpenCC indices through; legacy `10000 + slot` indices remain accepted as a fallback. `DeliveryUrl` mirrors real Jellyfin external subtitle stream ticks (`0` on DirectPlay/HLS VOD) instead of injecting `PlaybackInfo.StartTimeTicks`, preventing resumed-playback timestamp shifts.

## Storage layout

All plugin state lives under `<IApplicationPaths.DataPath>/plugins/SubtitleTranslator` (and materialized subtitle byte cache under `<IApplicationPaths.CachePath>/subtitle-translator`):

| Path | Contents |
| --- | --- |
| `<DataPath>/plugins/SubtitleTranslator/glossaries/{seriesKey}.json` | Series or movie-collection delta glossary (character/proper-noun entries with locale map, provenance, and series brief notes). |
| `<DataPath>/plugins/SubtitleTranslator/ir/{itemId}/{templateKey}.ir.json` | Canonical tokenized episode/movie translation IR (`templateKey` = `group:{swapGroup}` or `profile:{profileId}`), including source cues, formatting flags, tokenized translations, and chunk warnings. |
| `<DataPath>/plugins/SubtitleTranslator/checkpoints/{itemId}/{templateKey}.checkpoint.json` | Per-window Pass 2 checkpoint saved after every scene window; deleted upon episode completion so interrupted runs resume seamlessly. |
| `<DataPath>/plugins/SubtitleTranslator/jobs.json` | Persistent translation job queue state (queued, running, completed, completed-with-warnings, failed, cancelled) with per-job token usage. |
| `<DataPath>/plugins/SubtitleTranslator/provider-usage.json` | Active-provider cumulative token counter; resets automatically whenever the configured `LlmBaseUrl` changes. |
| `<DataPath>/plugins/SubtitleTranslator/regional-terms.json` | User-editable global Regional Term Table (`termId` -> source/canonical form + per-locale overrides). |
| `<DataPath>/plugins/SubtitleTranslator/overrides.json` | Per-series overrides (forced source track language/index, linked movie glossary key, opt-in flag). |
| `<CachePath>/subtitle-translator/` | Bounded on-disk materialized subtitle cache (auto-pruned above 500 `.sub` files) keyed by `(itemId, profileId, format, irHash, glossaryVersion, regionalVersion, bilingual, stripSdh)`, plus optional daily-rotated verbatim LLM debug logs under `llm-debug/llm-debug-YYYY-MM-DD.jsonl` (off by default, pruned by `LlmDebugLogRetentionDays`). |

### Glossary scoping (`seriesKey`)

- **TV Episode / Series:** Verified external ID (`imdb:tt...` or `tmdb-tv:...`), falling back to `jf-series:{seriesId:N}`. Shared across all seasons and episodes of the series.
- **Movie:** If explicitly linked in `overrides.json`, uses the linked key; otherwise if the movie belongs to a Jellyfin `BoxSet` or TMDb `belongs_to_collection`, uses `tmdb-col:{collectionId}` or `jf-boxset:{boxSetId:N}`; otherwise standalone `imdb:tt...` / `tmdb-movie:...` / `jf-item:{itemId:N}`.

## Code map

| Path | Responsibility |
| --- | --- |
| `src/Jellyfin.Plugin.SubtitleTranslator/Plugin.cs` | `BasePlugin<PluginConfiguration>` entry point and `IHasWebPages` registration. |
| `src/Jellyfin.Plugin.SubtitleTranslator/PluginServiceRegistrator.cs` | DI registration for services, background job worker, library watcher, `ISubtitleProvider`, `IScheduledTask`, and ordered MVC filter. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Configuration/PluginConfiguration.cs` | Serializable XML configuration (LLM endpoints/models, profiles, source selection policy, auto-translate rules, track labels). |
| `src/Jellyfin.Plugin.SubtitleTranslator/Configuration/TargetProfile.cs` | Dialect-agnostic target profile model and starter presets (`zh-hk-written`, `zh-tw-written`, `yue-hk-spoken`, `en-us`). |
| `src/Jellyfin.Plugin.SubtitleTranslator/Configuration/configPage.html` | Embedded phone-first Dashboard UI (4 tabs: Settings, Profiles & Terms, Queue & Translate, Glossaries & Preview). |
| `src/Jellyfin.Plugin.SubtitleTranslator/Models/SubtitleCue.cs` | Normalized cue model (`Index`, `Start`, `End`, `Text`, `HasItalics`, `TopAligned`, `IsSdhOnly`, `SpeakerHint`). |
| `src/Jellyfin.Plugin.SubtitleTranslator/Models/SeriesGlossary.cs` | Series delta glossary, entity entries (`char`, `place`, `org`, `term`), localized values, and provenance (`user`, `wiki`, `tmdb`, `llm`). |
| `src/Jellyfin.Plugin.SubtitleTranslator/Models/CanonicalSubtitleIr.cs` | Canonical episode template IR (`*.ir.json`), scene-window checkpoints, and chunk warning metadata. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Models/TranslationJob.cs` | Persistent job queue record with progress (`CompletedWindows`, `TotalWindows`), warnings, and error details. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/SubtitleParser.cs` | Deterministic parser for SRT, WebVTT, ASS/SSA, and Jellyfin JSON subtitles; extracts essential formatting (`<i>`, `{\an8}`), strips ASS `\p1` vector drawings and karaoke codes, preserves SDH cues for Pass 1/2 context. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/SubtitleRenderer.cs` | Renders materialized cues to SRT, WebVTT (with optional `X-TIMESTAMP-MAP`), ASS, or Jellyfin JSON; supports bilingual stacking and SDH bracket stripping. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/SourceTrackSelector.cs` | Chooses the best source text track per configuration (original-audio-first or fixed language priority), preferring SDH/CC (`IsHearingImpaired`) over clean, with per-series override support. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/MetadataEnrichmentService.cs` | Deterministic C# waterfall: Jellyfin `ILibraryManager` -> Wikidata/Wikipedia (`api.php` sitelink + cast section) -> TMDb API (`aggregate_credits` / `credits` / collection ID), with cross-check guard against Jellyfin `Overview` and `People[].Role`. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/OpenAiCompatibleLlmClient.cs` | Tool-free OpenAI-compatible HTTP client supporting resolved Pass 1 / Pass 2 endpoints, `<think>...</think>` stripping, JSON-block extraction, timeout, and exponential backoff. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/EffectiveTranslationSettings.cs` | Built-in defaults and 3-tier override resolver (`Built-in Default -> Global Override -> Per-Profile Override`) for LLM routing, temperature, context caps, window sizes, and prompt templates. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/PostNormalizerService.cs` | Pluggable deterministic post-normalizer (`opencc:t2hk`, `opencc:t2twp`, `opencc:t2s`, `opencc:s2hk`, `opencc:s2twp`, `none`) via thread-safe `OpenccNetLib` pool plus global Regional Term Table overrides. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/SubtitleMaterializer.cs` | Resolves `{{char:...}}` / `{{place:...}}` / `{{org:...}}` / `{{term:...}}` from Series Glossary + `namingPolicy`, applies `PostNormalizerService`, strips SDH brackets if configured, optionally stacks bilingual lines, and caches output bytes. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/SourceTimingResyncService.cs` | Automatically detects modified external source subtitle files (e.g. after Bazarr `subsync` / `ffsubsync` / `alass`) via a fast stat check, safely copies updated cue `StartMs`/`EndMs` onto matching cues in `*.ir.json` at zero LLM cost, and invalidates materialized caches. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/PluginDataStore.cs` | Thread-safe atomic JSON persistence for glossaries, canonical IRs, checkpoints, jobs, regional terms, and series overrides. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/TranslationPipelineService.cs` | Orchestrates Pass 1 (Story Bible + Glossary Delta), Pass 2 (sequential overlapping scene windows with prior translated tail + source lookahead, cue/placeholder validation, smaller-chunk retry, plain-text warning fallback, per-window checkpointing), and sidecar export. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/TranslationJobQueueService.cs` | `IHostedService` background queue worker supporting sequential-by-series (default) or parallel episode execution, retry/cancel, and real-time progress updates. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/VirtualSubtitleService.cs` | Injects ready translated virtual `MediaStream` entries with contiguous array-aligned indices (plus legacy `10000+` fallback) into `MediaSourceInfo` / `BaseItemDto`, mirrors Jellyfin's external `DeliveryUrl` start ticks, and serves materialized subtitles on demand. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Filters/TranslatorPlaybackActionFilter.cs` | Outer ordered `IAsyncActionFilter` (`Order = -100`) intercepting `PlaybackInfo`, item DTO endpoints, and `SubtitleController.GetSubtitle` / `GetSubtitleWithTicks`. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Providers/LlmSubtitleProvider.cs` | Jellyfin `ISubtitleProvider` implementing fast-hit + background-queue behavior from Jellyfin's built-in Subtitle Search menu. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Tasks/AutoTranslateScheduledTask.cs` | Jellyfin `IScheduledTask` scanning opted-in libraries, series, and tags with skip-if-exists and max-episodes-per-run caps. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Services/LibraryAutoTranslateWatcher.cs` | `IHostedService` subscribing to `ILibraryManager.ItemAdded` / `ItemUpdated` to enqueue newly added opted-in items automatically. |
| `src/Jellyfin.Plugin.SubtitleTranslator/Api/SubtitleTranslatorController.cs` | Admin REST API under `/Plugins/SubtitleTranslator/...` powering the Dashboard UI (LLM test, profiles, regional terms, library browser, job queue, glossary editor, cue preview, SRT export). |

## Request & pipeline flows

### 1. Translation pipeline (Pass 1 + Pass 2)

1. **Source acquisition:** Resolve item from `ILibraryManager`, pick source track via `SourceTrackSelector`, extract subtitle text via `ISubtitleEncoder.GetSubtitles`, parse with `SubtitleParser` (keeping SDH cues and essential `<i>`/`{\an8}` flags).
2. **Metadata enrichment:** Read live Jellyfin item/series fields (`Name`, `OriginalTitle`, `Overview`, `Genres`, `ProductionYear`, `People[].Role`, `ProviderIds`). Look up Wikidata → Wikipedia cast section and optional TMDb credits, running the cross-check guard before merging new `wiki`/`tmdb` entries into `{seriesKey}.json` (never overwriting `user` entries).
3. **Pass 1 (Story Bible & Glossary Delta):** Send show/episode metadata, existing glossary, and a sampled/compressed script digest to the Pass 1 model. Parse the structured JSON response for episode tone/register notes, speaker relationship hints, and any newly discovered characters/places/orgs/terms (`llm` provenance). Persist updated glossary.
4. **Pass 2 (Sequential overlapping scene windows):** Split cues into scene-sized windows (40–60 cues, preferring natural time gaps ≥ 2s). Resume from `*.checkpoint.json` if present. For each window:
   - Include Story Bible, relevant glossary slice (with canonical `{{type:id}}` placeholder IDs), the last ~5–10 **already-translated** cues as read-only prior context, and the next ~5–10 **source** cues as read-only lookahead.
   - Validate deterministic cue ID alignment and placeholder integrity.
   - On validation failure, split the window into smaller sub-chunks (halving down to 10 cues) and retry. If a micro-chunk still drops placeholders after retries, accept the plain translated text with a chunk warning flag rather than failing the episode.
   - Atomically save `*.checkpoint.json` after each completed window.
5. **Finalize IR:** Write `*.ir.json`, delete the checkpoint file, and invalidate any stale materialized cache for that item.

### 2. Virtual track injection & playback

1. On `GET /Items/...` and `POST /Items/{id}/PlaybackInfo`, `TranslatorPlaybackActionFilter` checks if the client requested one of this plugin's assigned virtual indices (or legacy `>= 10000`); if so, stashes the resolved profile ID and sets `SubtitleStreamIndex = -1` so `StreamBuilder` neither errors nor burns in another track.
2. After the controller runs, `VirtualSubtitleService` checks which enabled target profiles have a ready canonical IR for the item (either matching `profile:{id}` or `group:{swapGroup}`) and injects a virtual `MediaStream` for each (hiding any duplicate when a matching physical track was already written for that profile).
3. When the player fetches `/Videos/{id}/{sourceId}/Subtitles/{virtualIndex}/0/Stream.{format}`, `SourceTimingResyncService` first checks via a single file stat whether the backing external source `.srt` was updated on disk (e.g., by Bazarr `subsync`) and copies synced cue timings into `*.ir.json` at zero LLM cost when cues match. `SubtitleMaterializer` then resolves placeholders from the live glossary + regional term table, applies `postNormalizer` (e.g., `OpenccNetLib`), formats via `SubtitleRenderer` (single-language or bilingual, SDH stripped or kept), caches the bytes, and returns the subtitle with proper MIME type and optional WebVTT `X-TIMESTAMP-MAP`.

### 3. Jellyfin Subtitle Search (`ISubtitleProvider`)

1. `Search(...)` advertises enabled target profiles matching the requested Jellyfin language code for any item that has a translatable text source track.
2. `GetSubtitles(id, ct)`:
   - **Fast-hit:** If the canonical IR already exists, immediately materialize the requested profile to SRT and return it to Jellyfin.
   - **Background queue:** If not yet translated, enqueue a high-priority background job in `TranslationJobQueueService` and throw a clear, user-readable message (`"Translation queued in background; the virtual subtitle track will appear in your player once complete."`) so the client never hangs or hits an HTTP timeout.
