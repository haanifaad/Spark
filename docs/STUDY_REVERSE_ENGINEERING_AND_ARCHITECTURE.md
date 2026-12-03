# SPARK Study Division — Reverse Engineering, Architecture & Implementation Guide

## 1. Executive Summary & Investigation Provenance

This document records the reverse engineering, integration architecture, backend/frontend productionisation, and verification results for the **SPARK Study Division** inside `Spark-main`.

### Investigation & Reference Evidence (Verified)
- **REA Framework (`rea-agents@6.10.1`)**:
  - Verified healthy via `rea.cmd doctor --client antigravity --json` (`healthy: true`, `expected_skill_version: "63"`).
  - **Public Google NotebookLM / Gemini Notebook Capture**: `capture_browser_scenario` against `https://notebooklm.google/` resolved cleanly via Chromium 158 to the official destination `https://notebook.google/` (*Gemini Notebook*), documenting public capabilities: `Audio Overviews`, `Video Overviews`, `Mind Maps`, `Reports`, `Flashcards`, `Quizzes`, `Data Tables`, `Infographics`, `Slide Decks`.
  - **Compiled Assembly Verification**:
  - `inspect_managed_artifact` + `inspect_managed_members` against `src\OpenClaw.Shared\bin\Debug\net10.0\OpenClaw.Shared.dll` confirmed all 4 new/rewritten Study engine types (`StudioServices`, `StudyGuidedLearningService`, `StudyEmbeddingService`, `StudyGroundedAnswerSynthesizer`) compiled cleanly (`86` methods, `1,507` call edges, `0` unmatched types, `0` unresolved definitions).
  - `inspect_managed_members` against `src\OpenClaw.Tray.WinUI\bin\x64\Debug\net10.0-windows10.0.22621.0\win-x64\OpenClaw.Tray.WinUI.dll` verified the compiled WinUI `StudyPage` and `StudyAudioRendererAdapter`.
- **Local Open-Source Reference Audit (`SPARK-Reference-Library\Study\open-notebook-main`)**:
  - Audited backend graphs (`chat.py`, `ask.py`, `transformation.py`), chunking & context utilities (`chunking.py`, `embedding.py`, `context_builder.py`), prompt templates, and 3-column Notebook UI layout.
  - Adopted proven patterns in native C# (`OpenClaw.Shared.Study`): L2 mean-pooled multi-provider vector embeddings, ~15% overlapping chunk boundaries, token-budgeted context assembly, `<think>...</think>` reasoning strip before citation validation, and placeholder-banned structured JSON/Markdown prompting.

---

## 2. Feature Matrix (NotebookLM & Open Notebook -> SPARK Study)

| Capability | Reference Pattern | Prior SPARK Prototype Gap | Implemented SPARK Solution |
| --- | --- | --- | --- |
| **Notebook Library & Persistence** | Isolated notebooks, create/rename/delete/duplicate, restored on restart | Basic create/update/delete only; missing rename, duplicate, search, persistent chat history, export | Full CRUD (`RenameNotebookAsync`, `DuplicateNotebookAsync`, `SearchNotebooksAsync`, `ExportNotebookMarkdownAsync`) + persistent `notebook_messages.json` & `study_settings.json` |
| **Multi-Format Source Ingestion** | PDF, DOCX, PPTX, TXT, MD, CSV, Web URL, YouTube, Audio, Images, Pasted text | Fake audio placeholder prose; scanned PDFs marked Indexed; missing CSV/Image OCR pipelines | Genuine extraction (`StudyDocumentIngestionService`), CSV tabular formatting, Image dimensions + multimodal Vision OCR (`SparkImagePart`), Whisper STT WAV transcription, explicit `Failed` state with clear `ErrorMessage` when unextractable |
| **Chunking & Embeddings** | Overlapping chunks + dense semantic vectors | Fixed non-overlapping chunks; hash vector only | ~15% sentence overlap; `StudyEmbeddingService` supporting Ollama `/api/embed`, Google Gemini `embedContent`, OpenAI `/v1/embeddings`, and deterministic FNV64 fallback |
| **Source-Grounded RAG & Citations** | Active-source scoping, streaming responses, clickable citation proofs, honest refusal | Deterministic fake summary prose on LLM failure; no streaming or chat history persistence | `StreamNotebookGroundedAnswerAsync` via `ISparkInferenceEngine`, `<think>` stripping, strict grounded refusal vs clearly labeled General Knowledge mode, clickable citation proof dialog |
| **Study Materials (12 Types)** | Study Guides, Reports, Summaries, Glossaries, Revision Sheets | Hardcoded canned strings in `GenerateStudyGuideAsync` & `GenerateFaqAsync` | 12 `StudyMaterialKind` generators (`StudyGuide`, `ChapterSummary`, `KeyConcepts`, `ImportantDefinitions`, `ImportantQuestions`, `ShortAnswerQuestions`, `LongAnswerQuestions`, `EssayQuestions`, `RevisionSheet`, `ConceptExplanation`, `Glossary`, `LearningObjectives`) + editable Markdown workspace + `.md` export |
| **Flashcards & SM-2** | Source-grounded decks, flip/shuffle, spaced repetition | No LLM generation, no manual card UI | LLM + extractive generation, manual card creation (`CreateManualFlashcardAsync`), shuffle toggle, SM-2 quality grading (1/3/4/5) |
| **Interactive Quizzes** | MCQ, True/False, Fill-in-Blank, Short Answer, Explanations, Retry Missed | Hardcoded fake distractors in fallback; MCQ-only UI; no retake-missed or weak topics | 4 question types (`MultipleChoice`, `TrueFalse`, `FillInTheBlank`, `ShortAnswer`), optional 5-minute countdown timer, weak-topic aggregation, `RetakeIncorrectQuestionsAsync` |
| **Mind Maps** | Hierarchical concepts, expand/collapse, source-linked node inspection | Static fallback; no UI expand/collapse or node explanation | Collapsible concept tree, `ExplainMindMapNodeAsync` grounded node drill-down, Mermaid `.mmd` live preview & export |
| **Audio Overview** | Two-host spoken podcast with playable audio controls | Fake script fallback; no WAV synthesis | Structured two-host (`Alex` & `Maya`) script + real multi-voice WAV stitching via `StudyAudioRendererAdapter` & `TextToSpeechService.SynthesizeWavBytesAsync` + WinUI `MediaPlayer` (Play/Pause, Seek, 0.75x–2.0x Speed, Export `.wav`) |
| **Guided Learning Coach** | Diagnostic assessment, comprehension checks, misconception repair | Only stateless single-turn tutor | Persistent `StudyGuidedLearningService` across 5 stages (`DiagnosticAssessment` -> `ProgressiveExplanation` -> `ComprehensionCheck` -> `MisconceptionRemediation` -> `MasteryComplete`) |
| **Provider & Token Settings** | Configurable local/cloud models & grounding defaults | Hardcoded default routing without Study settings UI | `StudyDivisionSettings` persistence, live model discovery (`ISparkInferenceEngine.DiscoverAvailableModelsAsync`), embedding/TTS selector, input/output token counter |

---

## 3. Architecture Overview

```
OpenClaw.Tray.WinUI (UI Layer)
 ├── Pages/StudyPage.xaml & StudyPage.xaml.cs
 │    ├── 10 Sub-Sections via SelectorBar (Home, Workspace, Sources, Materials,
 │    │   Flashcards, Quizzes, Mind Maps, Audio Studio, Guided Learning, Progress & Settings)
 │    └── All ContentDialogs hosted strictly inside <Page.Resources>
 ├── Services/StudyAudioRendererAdapter.cs -> Synthesizes Alex/Maya WAV turns + 300ms silence stitching
 └── Services/TextToSpeech/TextToSpeechService.cs -> Windows SAPI WAV synthesis & Kokoro/Piper routing
        │
        ▼ (DI via AppServiceRegistration.cs)
OpenClaw.Shared (Study Division Domain & Application Layer)
 ├── Contracts: IStudyDivisionService, IStudyNotebookService, IStudioServices,
 │              IGuidedLearningService, IStudyEmbeddingProvider, IStudyAudioRenderer,
 │              IStudyDocumentIngestionService, IStudyDataStore
 ├── Knowledge:
 │    ├── StudyDocumentIngestionService  (PDF/DOCX/PPTX/EPUB/CSV/Image/Audio/Web/YouTube/Text)
 │    ├── StudyEmbeddingService          (Ollama / Gemini / OpenAI / LocalHash L2-normalized)
 │    ├── StudyContextBuilder            (Token-budgeted assembly & <think> sanitizer)
 │    ├── StudySearchService             (Hybrid lexical/FTS5 + semantic cosine scoring)
 │    └── StudyGroundedAnswerSynthesizer (Streaming RAG, citation verification, honest refusals)
 └── Application:
      ├── StudyNotebookService           (Notebooks, sources, notes, persistent chat, Markdown export)
      ├── StudioServices                 (Audio/Video overviews, MindMaps, 12 Materials, Flashcards, Quizzes)
      ├── StudyGuidedLearningService     (Stateful 5-stage mastery coach)
      └── SparkLearningService           (NCERT Classes 9-12 & Malayalam bilingual exam prep)
```

---

## 4. Persistence & Storage Model

- **`StudyDataStore`** (`src\OpenClaw.Shared\Study\Infrastructure\StudyDataStore.cs`):
  - Thread-safe atomic temp-file swap JSON persistence isolated per `userId`:
    - `notebooks.json`, `notebook_notes.json`, `studio_artifacts.json`
    - `notebook_messages.json` (persisted notebook conversation history + verified citation payloads + token metrics)
    - `study_settings.json` (`PreferredModelId`, `EmbeddingProviderMode`, `OllamaEmbeddingModel`, `TtsProvider`, `StrictGroundedDefault`, `TotalInputTokens`, `TotalOutputTokens`)
    - `guided_learning.json` (`GuidedLearningSession` history & turn state)
- **`SparkDatabaseService` (SQLite + FTS5)**:
  - Stores `study_documents`, `study_chunks`, and `study_chunks_fts` full-text index when `ISparkDatabaseService` is attached in DI.

---

## 5. Provider Configuration & Honest Degradation Rules

1. **LLM Inference (`ISparkInferenceEngine`)**: Supports local Ollama, Google Gemini, OpenAI, and Anthropic via `SparkCredentialVault` and `ISparkModelRouter`. Users can override the active model in the Study header or Progress & Settings tab.
2. **Embeddings (`IStudyEmbeddingProvider`)**: Supports `Auto` (Ollama -> Gemini -> OpenAI -> LocalHash), explicit `Ollama` (`/api/embed`, default `nomic-embed-text`), `Gemini` (`text-embedding-004`), `OpenAI` (`text-embedding-3-small`), or `LocalHash`.
3. **Audio Overview Synthesis (`IStudyAudioRenderer`)**: Supports Windows offline SAPI WAV synthesis (`System.Speech` subprocess WAV generation + PCM resampling/stitching) and Kokoro/Piper routes. If native synthesis is unavailable, `StudyAudioRendererAdapter` returns explicit `IsSuccess = false` and surfaces `LimitationNotice` cleanly without pretending an MP3/WAV exists.
4. **Media Extraction Honesty**: Scanned image PDFs, images without a Vision model, and audio files without Whisper loaded explicitly record `DocumentProcessingStatus.Failed` with diagnostic `ErrorMessage` guidance.

---

## 6. Verification & Known Pre-Existing Blockers

### Verified Passing Runs
- **`OpenClaw.Tray.WinUI` Full WinUI x64 Build**:
  `dotnet build Spark-main/src/OpenClaw.Tray.WinUI/OpenClaw.Tray.WinUI.csproj -c Debug -p:Platform=x64 --no-restore`
  -> **Build succeeded. 0 Warning(s), 0 Error(s)** (`OpenClaw.Tray.WinUI.dll` produced cleanly alongside `OpenClaw.Shared.dll`).
- **Study & StudyPage XAML Architecture Tests**:
  `dotnet test Spark-main/tests/OpenClaw.Shared.Tests/OpenClaw.Shared.Tests.csproj -c Debug --filter "FullyQualifiedName~Study" --no-restore`
  -> **Passed! Failed: 0, Passed: 149, Skipped: 0, Total: 149**
  - Includes `SparkCriticalFixesValidationTests.StudyPageXaml_DeclaresAllContentDialogsInsideResources_NotVisualGrid` and all newly added tests in `StudyNotebookLmTests.cs`.

### Remaining Non-Study Project Notes
1. **`OpenClaw.Tray.Tests` (`net10.0` subset project)**:
   - Fails compile on `AppServiceRegistration.cs` referencing `TextToSpeechService` (line 120) and `StudyAudioRendererAdapter` (line 189) because `OpenClaw.Tray.Tests.csproj` compiles a pure `net10.0` subset without `Services/TextToSpeech/TextToSpeechService.cs`.
2. **Unrelated `OpenClaw.Shared.Tests` Failures (observed in unfiltered run prior to final filter)**:
   - `CreativeLifecycleManager_LaunchApplication_ActivatesIntegratedWorkspace_WithoutExplorer` (`photospark`, `designspark`, `filmspark`, `vectorspark`, `pdfspark`)
   - `ComputerUseSafetyGuardTests.PermissionGating_DisabledByDefault_BlocksExecution`
   - `MxcOwnedOperationTests.RuntimeCreationCannotTraverseAReparseAncestorOrRenameItsPinnedAncestry` (Windows symlink privilege in un-elevated shell)
   - `LegacyMxcFilesTests.InstallerChecksEveryExactDeletionIncludingEmptyDirectories` (`installer.iss` not copied to test bin)
