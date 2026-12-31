# Jellyfin 語境感知大語言模型字幕翻譯外掛（Context-Aware Subtitle Translator）

[English](README.md) | 繁體中文

這是一個獨立自足的 **Jellyfin 12.1.x（`.NET 10`）** 伺服器外掛，專為劇集與電影級質素、不限語言及方言的 LLM 字幕翻譯而設。外掛會結合單集劇情脈絡、SDH／CC 說話者與情緒標示，以及每套劇集獨立維護的詞彙表進行翻譯，並以**原生虛擬字幕軌**形式直接提供給所有 Jellyfin 客戶端（Web、iOS、Swiftfin、Android TV 等），全程不會改動你的媒體資料夾。

## 主要功能

- **兩階段語境翻譯（無需 Tool Calling，兼容任何 OpenAI 格式介面）：**
  - **第一階段（劇情設定與詞彙表）：** 綜合 Jellyfin 元資料、Wikidata／維基百科演員角色資料、可選的 TMDb 演職員表及抽樣對白，建立單集語氣指引與劇集詞彙表（涵蓋角色全名、簡稱／暱稱別名、地名、組織及反覆出現的家族／稱謂詞條）。
  - **第二階段（重疊場景視窗翻譯）：** 按 40–60 句場景視窗順序翻譯，並附帶前段已譯對白與後段原文預覽；內置嚴格的 1 對 1 字幕編號對齊檢查、分塊自適應重試與逐視窗斷點續譯。
- **標準化詞元模板與零成本即時重渲染：**
  - 將帶類型實體佔位符（`{{char:...}}`、`{{place:...}}`、`{{org:...}}`、`{{term:...}}`）的譯文儲存在 Jellyfin 外掛資料目錄下。
  - 修改任何詞彙表譯名或地區用語後，所有對應的虛擬字幕軌會在數毫秒內即時更新，無需再次呼叫 LLM，並支援零額外成本的雙語字幕（譯文＋原文）。
  - 當外部來源 `.srt` 在磁碟上更新時（例如經 Bazarr `subsync`、`ffsubsync` 或 `alass` 自動校時後），外掛會以零 LLM 成本自動同步時間軸。
- **不限語言與方言的目標設定檔：**
  - 內置多地區及方言預設清單，涵蓋香港書面繁體中文（`zh-HK`）、台灣書面繁體中文（`zh-TW`）、馬來西亞／新加坡中文（`zh-MY`）、中國大陸簡體中文（`zh-CN`）、香港口語粵語（`yue-HK`）、台灣口語（`zh-TW`）、英文（`en-US`、`en-GB`）、西班牙文（`es-ES`、`es-MX`、拉普拉塔地區 *voseo* `es-AR`）、葡萄牙文（`pt-BR`、`pt-PT`）、法文（`fr-FR`、魁北克法文 `fr-CA`）、德文（`de-DE`、`de-AT`）、日文（`ja-JP`）及韓文（`ko-KR`）。
  - 支援可選的串聯式 OpenCC 繁簡與地區字形標準化（`opencc:s2t+t2hk`、`opencc:s2t+t2twp`、`opencc:t2s`）以及全域地區用語對照表。
- **靈活的模型與推理控制：**
  - 三層覆寫架構（`內置預設 → 全域設定 → 單一設定檔覆寫`），可獨立指定第一階段／第二階段端點與模型、各階段思考深度（`default`、`off`、`minimal`、`low`、`medium`、`high`、`max`）、溫度、上下文上限與系統提示詞。
  - 內置當前供應商 Token 用量統計（切換端點時自動歸零），並提供可選的每日輪轉 LLM 原文除錯 JSONL 日誌（儲存於 Jellyfin 快取目錄）。
- **流暢共存與手機優先後台介面：**
  - 採用連續陣列對齊的虛擬字幕索引（`MediaStreams[index] == stream`）及外層順序 MVC 過濾器（`Order = -100`），確保在 Jellyfin Web、Jellyfin iOS、Swiftfin 及 Android TV 穩定顯示，並與 `jellyfin-opencc` 和諧共存。
  - 全部操作均可於 Jellyfin 後台完成：預設下拉選單、即時 `/models` 模型偵測、結構化詞彙表／別名／用語編輯器、可搜尋的字幕對照預覽，以及一鍵匯出 `.srt` 實體外掛字幕。

## 系統需求

- **Jellyfin 伺服器：** `12.1.x`（`.NET 10`）
- **LLM 端點：** 任何兼容 OpenAI `/v1/chat/completions` 格式的端點（雲端 API 如 Z.ai GLM、OpenAI、OpenRouter、LiteLLM，或本機 Ollama／LM Studio／llama.cpp／vLLM）
- **建置工具（可選）：** `.NET 10 SDK`（僅自行從原始碼編譯時需要）

## 安裝方式

### 方式 A：Jellyfin 外掛儲存庫（推薦，支援一鍵更新）

1. 在 Jellyfin 開啟 **控制台（Dashboard）→ 外掛（Plugins）→ 管理儲存庫（Manage Repositories／Repositories）**。
2. 新增儲存庫並貼上以下網址：

```text
https://raw.githubusercontent.com/kneadloaf/jellyfin-subtitle-translator/master/manifest.json
```

3. 切換到 **目錄（Catalog）**，找到 **Context-Aware Subtitle Translator**，點擊 **安裝（Install）** 並重新啟動 Jellyfin。

### 方式 B：從 GitHub Release 壓縮檔安裝

1. 前往 [GitHub Releases](https://github.com/kneadloaf/jellyfin-subtitle-translator/releases/latest) 下載最新的 `jellyfin-subtitle-translator_<version>.zip`。
2. 在 Jellyfin 資料目錄建立外掛資料夾，例如 `<JellyfinData>/plugins/Context-Aware Subtitle Translator_<version>/`，將壓縮檔內的三個 DLL 檔案解壓至該資料夾：
   - `Jellyfin.Plugin.SubtitleTranslator.dll`
   - `OpenccNetLib.dll`
   - `ZstdSharp.dll`
3. 重新啟動 Jellyfin，並於 **控制台 → 外掛** 確認 **Context-Aware Subtitle Translator** 狀態為 **Active（運作中）**。

### 方式 C：從原始碼編譯

```bash
dotnet restore Jellyfin.Plugin.SubtitleTranslator.sln
dotnet build Jellyfin.Plugin.SubtitleTranslator.sln -c Release
dotnet test Jellyfin.Plugin.SubtitleTranslator.sln -c Release
```

將 `src/Jellyfin.Plugin.SubtitleTranslator/bin/Release/net10.0/` 內的 `Jellyfin.Plugin.SubtitleTranslator.dll`、`OpenccNetLib.dll` 及 `ZstdSharp.dll` 複製至 `<JellyfinData>/plugins/Context-Aware Subtitle Translator_<version>/`，然後重新啟動 Jellyfin。

## 快速上手

1. 開啟 **控制台 → 外掛 → Context-Aware Subtitle Translator**。
2. 在 **Settings → LLM endpoint & models** 選擇供應商預設（或手動輸入 Base URL 與 API Key），點擊 **Fetch models from endpoint**，選擇第一階段與第二階段模型及思考深度（例如 `Medium`），按 **Test LLM connection** 測試通過後按 **Save settings**。
3. 在 **Profiles & terms** 啟用或自訂目標翻譯設定檔（以及可選的地區用語覆寫）。
4. 在 **Queue & translate** 搜尋電影、劇集或單集並點擊 **Translate**（或在 **Settings** 設定依媒體庫或標籤自動排程翻譯）。
5. 翻譯完成後，在任何 Jellyfin 播放器選取新增的虛擬字幕軌（例如 `繁體中文 (香港) (LLM)`）即可觀看。

## 專案文件

- [DESIGN.md](DESIGN.md) — 翻譯架構、目標設定檔、元資料查詢瀑布流與手機優先介面設計原則。
- [ARCHITECTURE.md](ARCHITECTURE.md) — 系統元件、檔案儲存結構、程式碼對照表與翻譯／播放流程。
- [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) — 內嵌第三方函式庫授權聲明（`OpenccNetLib`、OpenCC 詞庫、`ZstdSharp.Port`）。
- [AGENTS.md](AGENTS.md) — 建置／測試指令與程式開發代理協作規範。

## 授權條款

採用 MIT 授權條款，詳見 [LICENSE](LICENSE)。內嵌第三方函式庫之授權列於 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
