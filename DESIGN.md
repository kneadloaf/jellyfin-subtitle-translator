# Design

This document captures the architecture, design decisions, target profiles, metadata waterfall, and phone-first Dashboard UI rules for the plugin.

## Problem statement

Line-by-line machine or naive LLM subtitle translations produce unnatural literalisms and out-of-context mistakes (for example, `"mm"` translated as `毫米`, or `"That's it"` rendered literally instead of matching the speaker's intent and scene tone). Good subtitle translation depends on story context, non-spoken cues, target dialect/register, and consistent naming across episodes.

## User decisions

- Keep this translator as a separate plugin from `jellyfin-opencc` (which stays instant, local, and offline for dictionary-based Simplified → Traditional conversion) (user decision, 2026-12-30).
- Design the plugin to be **dialect- and language-agnostic**: any source language to any target BCP-47 locale/dialect and register, driven by configurable target profiles rather than hard-coding any single language. Ship a focused editable starter set (`zh-HK` written, `zh-TW` written, `yue-HK` colloquial Cantonese, `en-US`) with full UI to add/remove any locale, keeping the engine ready for a broader language-agnostic preset catalog if published later (user decision, 2026-12-30).
- Translation must incorporate drama-level context (show genre, era, synopsis, tone, speaker intent) rather than translating isolated lines (user decision, 2026-12-30).
- Prefer Closed Captions / SDH (`IsHearingImpaired`) tracks as translation input when available, because non-spoken cues (`[sighs]`, `[scoffs]`, `[door slams]`, `[SARAH]`) supply speaker identity, emotion, and scene transitions. Source language selection is configurable between "original audio language first, then fallback priority list" or "fixed global priority list", with per-series override and an output toggle to strip or keep translated SDH brackets (user decision, 2026-12-30).
- Jellyfin remains the single source of truth for show/episode titles, synopses, genres, year, cast (`People[].Role`), and `ProviderIds`; the plugin reads those live from `ILibraryManager` and never duplicates or re-indexes them (user decision, 2026-12-30).
- Store per-series translation glossaries and canonical episode templates inside the plugin's own data directory (not inside media folders by default), holding only the delta Jellyfin lacks: localized mappings & register notes for character names, plus **non-character proper nouns** (locations, organizations, factions, abilities/spells, in-universe items and jargon). Movies use standalone glossaries by default and automatically share a glossary when grouped in the same Jellyfin Collection / TMDb Collection (or manually linked) (user decision, 2026-12-30).
- Grammatically or idiomatically distinct varieties—whether spoken Cantonese (`yue-HK`), colloquial Taiwanese (`zh-TW` / `nan-TW`), Malaysian Chinese (`zh-MY`), Argentine *voseo* (`es-AR`), or Quebec spoken French (`fr-CA`)—run their own standalone LLM pass when native phrasing/grammar matters. Closely related written variants sharing sentence grammar (for example, written `zh-HK` / `zh-TW` / `zh-MY` / `zh-SG`, `es-ES` / `es-MX`, `pt-PT` / `pt-BR`, `en-US` / `en-GB`) can optionally share a canonical tokenized template via `swapGroup`, with **no privileged base locale** (whichever profile translates first anchors the group, and any profile can opt out into a full standalone rewrite) (user decision, 2026-12-30).
- Keep all metadata fetching (Jellyfin, Wikidata, Wikipedia, TMDb) and subtitle parsing deterministic in C# so the LLM requires **no tool-calling**, supporting local models over any OpenAI-compatible endpoint (Ollama, LM Studio, llama.cpp, vLLM) as well as cloud APIs, with optional split Pass 1 / Pass 2 model settings and deterministic cue/placeholder validation with smaller-chunk retry (user decision, 2026-12-30).
- Deliver translated subtitles as **virtual tracks** served dynamically from canonical IR in plugin data so glossary edits re-materialize immediately, plus an optional manual **export/write-sidecar `.srt`** action for external tools or players (user decision, 2026-12-30).
- Support four trigger paths: (1) manual on-demand trigger from the Dashboard (movie, episode, season, or series via job queue), (2) Jellyfin Scheduled Task, (3) automatic on library item added / scan for opted-in libraries, series, or Jellyfin tags (skipping items that already have a target subtitle by default, with optional max-episodes-per-run cap), and (4) Jellyfin built-in Subtitle Search (`ISubtitleProvider`) using **fast-hit + background queue** (return immediately if already translated; otherwise enqueue a background job without timing out and expose the virtual track when ready) (user decision, 2026-12-30).
- Preserve timing and **essential formatting cues only** (`<i>` italics and `{\an8}` / WebVTT top-of-screen alignment), skipping ASS vector drawings (`\p1`) and karaoke effects so output renders cleanly across all clients (user decision, 2026-12-30).
- Default to **single-language** target subtitles, with an optional per-profile **bilingual toggle** (Target stacked over Source) materialized from the same canonical IR at zero extra LLM cost (user decision, 2026-12-30).
- Order TV series batch translation **sequentially** by default (Ep 1 → Ep 2 → … so newly discovered glossary entries carry forward), with an optional setting to parallelize episodes for speed. Within an episode, run Pass 2 scene windows **sequentially**, feeding the last ~5–10 already-translated lines as read-only prior context plus ~5–10 upcoming source lines as lookahead (user decision, 2026-12-30).
- Bundle `OpenccNetLib` for optional deterministic `postNormalizer` phrase/script conversion (`t2hk`, `t2twp`, `t2s`, etc.) alongside a user-editable global Regional Term Table for overrides (user decision, 2026-12-30).
- Checkpoint after every completed scene window so retries resume where they left off; if a stubborn micro-chunk still drops placeholders after smaller-chunk retries, fall back to plain translated text with a warning badge rather than failing the whole episode (user decision, 2026-12-30).
- Virtual track display uses a configurable label template (default: `<Profile Name> (LLM)`), never forcing `IsDefault` unless the user opts into "Prefer translated track as default" (user decision, 2026-12-30).
- Ship Jellyfin + Wikidata/Wikipedia + TMDb metadata sources in v1; defer AniList GraphQL / Bangumi (fast follow-up) and optional web-search fallback for brand-new releases to v2 (user decision, 2026-12-30).
- Use a 3-tier override cascade (`Built-in default → Global override → Per-profile override`) for LLM routing/models, temperature, scene window/overlap sizes, Pass 1/Pass 2 context caps, optional `DisableThinking` flags, and system prompts, while always appending the deterministic JSON schema and placeholder contract guardrails in C# so custom prompts never break parsing (user decision, 2026-12-30).
- Track lightweight token usage (`prompt`, `completion`, `reasoning`, `total`, `calls`) per job and for the active provider only, automatically clearing the cumulative counter whenever the configured LLM provider changes instead of maintaining a multi-provider credential/accounting store (user decision, 2026-12-31).
- Group recurring short names, surnames, nicknames, and pet names as named alias `forms` under a single character `GlossaryEntry` (`{{char:id.formKey}}`) so Pass 1 learns them incrementally across episodes and Pass 2 never over-expands a short name into a full name (user decision, 2026-12-31).

## Dialect-agnostic target profiles

Every translation target is defined by a data-driven profile rather than language-specific code paths:

| Field | Purpose | Examples |
| --- | --- | --- |
| `id` | Stable slug for storage and virtual track routing | `zh-hk-written`, `zh-tw-written`, `yue-hk-spoken`, `en-us` |
| `displayName` | Human-readable label shown in Dashboard and track picker | `繁體中文 (香港)`, `繁體中文 (台灣)`, `粵語 (香港)`, `English (US)` |
| `locale` | Target BCP-47 language/region tag | `zh-HK`, `zh-TW`, `yue-HK`, `en-US`, `zh-MY`, `es-AR`, `fr-CA` |
| `register` | Target subtitle style / tone | `written-subtitle`, `colloquial-spoken`, `formal`, `period` |
| `swapGroup` | Optional grammar-compatible family for shared canonical templates (empty = full standalone LLM pass) | `zh-written`, `es-neutral`, `pt`, `en`; empty for `yue-HK` |
| `tmdbLanguage` | TMDb API localization parameter (with fallback chain) | `zh-HK`, `zh-TW`, `zh-SG`, `en-US`, `es-MX` |
| `wikipediaSite` / `variant` | Wikidata sitelink + optional MediaWiki variant | `zhwiki` + `zh-hk` / `zh-tw` / `zh-my` / `zh-sg`, `enwiki` |
| `namingPolicy` | Default proper-noun rule | `hybrid` (keep personal names, localize titles/places/orgs), `localize-all`, `keep-source` |
| `postNormalizer` | Optional deterministic post-pass (pluggable) | `opencc:t2hk`, `opencc:t2twp`, `opencc:t2s`, `none` |
| `bilingual` | Stack Target over Source during materialization (zero extra LLM cost) | `false` (default), `true` |
| `stripSdhCues` | Remove non-spoken bracketed SDH cues on output vs translate them | `true` (default), `false` |

### Built-in starter presets

| ID | Display Name | Locale | Register | `swapGroup` | `postNormalizer` | `namingPolicy` |
| --- | --- | --- | --- | --- | --- | --- |
| `zh-hk-written` | `繁體中文 (香港)` | `zh-HK` | `written-subtitle` | `zh-written` | `opencc:s2t+t2hk` | `hybrid` |
| `zh-tw-written` | `繁體中文 (台灣)` | `zh-TW` | `written-subtitle` | `zh-written` | `opencc:s2t+t2twp` | `hybrid` |
| `yue-hk-spoken` | `粵語 (香港)` | `yue-HK` | `colloquial-spoken` | *(none)* | `opencc:s2t+t2hk` | `hybrid` |
| `en-us` | `English (US)` | `en-US` | `written-subtitle` | `en` | `none` | `localize-all` |

## Metadata & name-sourcing architecture

### 1. Metadata waterfall (v1, deterministic C#, parameterized by target profile)

1. **Jellyfin local database (`ILibraryManager`, zero network calls):** Live read of `Name`, `OriginalTitle`, `Overview` (series + episode), `Genres`, `ProductionYear`, `People[].Role`, `Tags`, `Collection`/`BoxSet`, and `ProviderIds`.
2. **Wikidata → target Wikipedia (`api.php`, free, no key):** Direct ID lookup (`Imdb` `P345` / `Tmdb` `P4983`, `P4947`) → resolve the target profile's `{wikipediaSite}` sitelink → fetch JSON section list (`prop=sections`) → fetch only the cast/character section using the profile's optional `variant`.
3. **TMDb API (`language={tmdbLanguage}` with configurable fallback chain, optional free key):** Official localized show/episode titles, collection ID (for movie franchise glossary sharing), and `aggregate_credits` / `credits`.
4. **Cross-check guard (learned from live library inspection, 2026-12-30):** Always verify any external `ProviderId` lookup against Jellyfin's actual episode `Overview` and `People[].Role` before merging into the glossary, so mixed/mismatched provider IDs cannot poison a show's names.

*Deferred to follow-up / v2:* AniList GraphQL and Bangumi anime providers; optional grounded web-search fallback for brand-new releases.

### 2. Name decision priority (automatic by default, human-overridable)

Each glossary entry stores localized values keyed by target locale (`values: { "zh-HK": "...", "zh-TW": "...", "en-US": "..." }`) plus provenance (`user`, `wiki`, `tmdb`, `llm`):

1. **User override (`user`)** — Always wins and is never overwritten by automated runs.
2. **Deterministic official lookup (`wiki` / `tmdb`)** — Fast, free, ID-matched official regional renderings for established shows.
3. **Pass 1 LLM extraction/translation (`llm`)** — Handles brand-new releases, minor locations, nicknames, and in-universe terms following the profile's `namingPolicy`.
4. **Optional human review in Dashboard** — Non-blocking; editing any entry immediately re-materializes all already-translated canonical templates in the matching `swapGroup` without re-calling the LLM.

## Dashboard UI design (phone-first)

All management lives inside Jellyfin's Dashboard plugin configuration page (`configPage.html`), designed phone-first for mobile and desktop browsers:

- **Phone-first layout:** Tested at 320 px and 390 px (iPhone 13) plus desktop widths; zero horizontal page overflow; 16 px minimum input font size to prevent iOS auto-zoom; 44 × 44 px minimum touch targets with ≥ 6 px spacing; safe-area awareness; light/dark theme parity via CSS variables inherited from Jellyfin with accessible fallbacks.
- **Zero raw syntax inputs (user decision, 2026-12-31):** Every structured or enumerated field uses prefilled dropdowns (with a Custom fallback where open-ended), interactive chip lists, or structured multi-row editors — never requiring users to hand-type `locale=name`, `key:source|locale=name;`, or OpenCC chain strings. Prompt and style editors use spacious, auto-growing textareas with an optional fullscreen expand modal.
- **Single-line horizontally scrollable tab bar** with right-edge fade and 4 tabs:
  1. **Settings** — Enable/disable toggle, Provider quick-fill selector + live **Fetch models** dropdowns for Pass 1 and Pass 2 (`/llm/models`), per-pass thinking levels (`default`/`off`/`minimal`/`low`/`medium`/`high`/`max`), temperature, timeout, live connection test, opt-in daily-rotated verbatim LLM debug log with configurable retention days, spacious global context budgets and Pass 1/Pass 2 system prompt editors (with fullscreen expand + built-in default viewer/copy), TMDb API key (optional), source track selection mode & interactive language priority chips, virtual track label template dropdown, auto-translate opt-in rules.
  2. **Profiles & Terms** — Add profiles from prefilled language presets; collapsible profile cards with prefilled dropdowns for Locale, Register, Post-normalizer, Naming policy, and Swap group (with Custom fallback), spacious Style notes, collapsible metadata-lookup details, and per-profile Advanced overrides; plus a structured Regional Term Table editor (source match chips + per-locale dropdown replacement rows).
  3. **Queue & Translate** — Search/browse Jellyfin libraries, series, seasons, and movies to enqueue translations for selected profiles; live job queue with per-window progress bars, token usage, warning badges, Retry / Cancel buttons, and one-click Export `.srt` sidecar action.
  4. **Glossaries & Preview** — Searchable, category-filterable (`All`, `Characters`, `Places`, `Orgs`, `Terms`) collapsible entity cards with multi-select bulk delete (`Select visible` / `Delete selected`), structured per-locale translation rows and structured short-name/alias rows (auto-generating alias keys transparently), spacious Series tone notes, plus searchable/paginated side-by-side Source vs Materialized Cue Preview.
- Every list renders explicit loading, error-with-Retry, and empty states, and every tap gives immediate visual feedback.
