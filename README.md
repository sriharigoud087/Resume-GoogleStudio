# 📄 ResumeTailor

> **AI-powered resume tailoring tool that automatically customizes your resume for each job posting — maximizing ATS keyword match scores, aligning your professional summary to the target role, and generating professional PDF & DOCX outputs.**

---

## ✨ Features

- 🤖 **Cloud LLM Tailoring** — Uses [Google AI Studio's](https://aistudio.google.com/) free-tier **Gemini API** (OpenAI-compatible endpoint) to intelligently tailor resume content, enrich bullet points, and adapt achievements to each job description. No local GPU or model required.
- 🔒 **PII Guardrail** — Before any data is sent to the Gemini cloud API, all personal contact fields (`Name`, `Email`, `Phone`, `LinkedIn`, `Location`) are stripped from the prompt. Your `master.json` retains full contact info locally, and the renderer re-applies it when producing PDF/DOCX outputs.
- ⏱️ **Rate-Limit Safe** — A configurable 5-second inter-job delay (overridable via `RESUME_TAILOR_DELAY_MS`) keeps batch runs safely under the 15 RPM free-tier ceiling. Automatic exponential back-off + `Retry-After` support handles transient 429 errors. Automatically falls back to `gemini-3.8-flash` on model-level quota exhaustion.
- 🎯 **Target Role Alignment** — Automatically extracts the authentic job title from the job description and aligns the first bullet of your Professional Summary: `[Exact Role from JD] with 5+ years of professional experience...`.
- 🌐 **Automated Job Scraping** — Reads target job listing URLs from an Excel workbook (`jobs.xlsx`) and scrapes each listing using a headless Chromium browser (Playwright), with support for client-rendered SPA frameworks (Workday, Greenhouse, Lever, etc.).
- 🔑 **Two-Pass Deterministic Keyword Injection**:
  - **Pass 1 (Comprehensive Tech Dictionary):** 200+ curated industry technologies across Cloud (AWS, Azure, GCP), .NET ecosystem, Frontend, Backend, Databases, AI/ML, DevOps, Security, and Testing.
  - **Pass 2 (Dynamic Extraction):** Scans for niche or emerging technologies, acronyms, and tech lists in the job description that aren't in the static dictionary.
- 👻 **Hidden White-Text Keyword Footer** — Technologies categorized under *"Additional Technologies"* are suppressed from the visible skills section and rendered at the very end of the document in white, micro-font text (`#ffffff`, 1.5pt) — completely invisible to human reviewers while remaining fully indexable by ATS parsers.
- 📊 **ATS Match Scoring** — Computes an ATS keyword match percentage, rating, matched keyword list, and keyword gaps for each tailored resume.
- 📎 **Multi-Format Document Output** — Generates publication-ready **PDF** (via Playwright/Chromium) and **Word DOCX** (via HtmlToOpenXml) alongside clean Markdown.
- 🗃️ **Smart Resume Caching** — Automatically parses your initial `resume.pdf` into a structured `master.json` on first run; subsequent executions load instantly from cache.

---

## 🧱 Architecture

```
jobs.xlsx  ──►  ExcelParser
                     │
                     ▼
              ScraperService  (Playwright / headless Chromium)
                     │  job description text
                     ▼
                LlmService  (OpenAI SDK → Google AI Studio Gemini)
                     │  • PII stripped before cloud call
                     │  • Single call per job: TailoredPatch (JSON)
                     │  • Rate-limit retry + model fallback
                     ▼
         JdKeywordInjector  (deterministic post-processing)
                     │  • 200+ KnownTech scan
                     │  • Dynamic tech extraction
                     │  • Bullet preservation & deduplication
                     │
                     ├──►  AtsScorer  (ATS keyword match %)
                     │
                     ▼
             ResumeRenderer  (HTML + Markdown)
                     │  • Real Contact info from master.json (never sent to cloud)
                     │  • Visible technical skills
                     │  • Hidden white-text keyword footer
                     │
          ┌──────────┴──────────┐
          ▼                     ▼
   DocumentConverter      DocumentConverter
     (PDF via               (DOCX via
      Playwright)            HtmlToOpenXml)
```

---

## 🚀 Getting Started

### Prerequisites

| Requirement | Details |
|---|---|
| **.NET** | .NET 10.0 SDK or later |
| **GEMINI_API_KEY** | Free Google AI Studio API key — see step 1 below |
| **Playwright** | Chromium browser binaries (installed automatically on first run) |

### 1. Get a free Gemini API Key

1. Visit **[https://aistudio.google.com/app/apikey](https://aistudio.google.com/app/apikey)** and sign in with your Google account.
2. Click **"Create API key"** — it's free, no credit card required.
3. Set the key as an environment variable:
   ```powershell
   # PowerShell (Windows)
   $env:GEMINI_API_KEY = "AIzaSy..."

   # CMD
   set GEMINI_API_KEY=AIzaSy...

   # Bash / macOS / Linux
   export GEMINI_API_KEY=AIzaSy...
   ```

> **Free-tier limits:** `gemini-3.5-flash-lite` — 15 RPM / 500 RPD — comfortably covers 30+ resumes/day with the built-in inter-job delay.

### 2. (Optional) Override the model

```powershell
# Use a different Gemini model
$env:GEMINI_MODEL = "gemini-3.8-flash"

# Disable the inter-job delay (paid tier / higher quota)
$env:RESUME_TAILOR_DELAY_MS = "0"
```

### 3. Prepare your inputs

Place the following files in the project root directory:

| File | Description |
|---|---|
| `resume.pdf` | Your master resume (only required on the **first** run to seed `master.json`) |
| `jobs.xlsx` | Excel workbook with job listing URLs in Column A (starting at row 2) |
| `master.json` | Generated automatically after first run; can be edited directly |

#### Updating Your Contact Information (Email, Phone, LinkedIn)
All contact information is preserved directly from `master.json`. To change your email, phone, or links:
1. Open `master.json`.
2. Edit the `"Contact"` object:
   ```json
   "Contact": {
     "Email": "your.email@example.com",
     "Phone": "+1 913 283 4909",
     "LinkedIn": "linkedin.com/in/yourprofile",
     "Location": "United States"
   }
   ```
3. Save the file. All future tailored resumes will immediately reflect the updated details.

> [!NOTE]
> Contact fields are **never sent to the Gemini API** — they are stripped before serialization and only re-applied by the local renderer when generating PDF/DOCX/Markdown outputs.

---

### 4. Build & Run

```bash
dotnet run
```

Output files are generated in `<build_output>/output/` (or `bin/Debug/net10.0/output/`):

- `Resume_1.pdf`
- `Resume_1.docx`
- `Resume_1.md`
*(numbered per job in `jobs.xlsx`, with automatic `_2`, `_3`, ... suffixes if files already exist)*

---

## ⚙️ CLI Flags

| Flag | Description |
|---|---|
| *(no flag)* | Default run — scrapes all URLs from `jobs.xlsx` and generates tailored resumes |
| `--preview` | Renders your master resume as-is to `Preview_Master.pdf`, `Preview_Master.docx`, and `Preview_Master.md` |
| `--dump-pdf` | Extracts raw text from `resume.pdf` and outputs to `extracted_pdf_text.txt` for parser debugging |
| `--re-render` | Re-renders all existing `*.md` files in the output directory to PDF and DOCX without calling the LLM |

```bash
dotnet run -- --preview
dotnet run -- --dump-pdf
dotnet run -- --re-render
```

---

## ⏱️ Rate Limiting & Quota

| Setting | Default | Override |
|---|---|---|
| Inter-job delay | `5000 ms` (5 s) | `$env:RESUME_TAILOR_DELAY_MS = "3000"` |
| Primary model | `gemini-3.5-flash-lite` | `$env:GEMINI_MODEL = "gemini-3.8-flash"` |
| Fallback model | `gemini-3.8-flash` | Automatic on quota error |
| Retry attempts | 5 (exponential back-off) | n/a |

**Free-tier throughput:** With a 5-second delay and one LLM call per job, the tool processes **12 resumes/min** at most, well within the 15 RPM ceiling. At 500 RPD, you can tailor up to **500 resumes/day** without paying anything.

---

## 🔍 How Tailoring Works

1. **Role Identification & Summary Alignment:**
   - The LLM and regex analyzer determine the exact job title from the posting (e.g. `"Senior .NET Developer"`, `"Full Stack Cloud Engineer"`).
   - The first bullet of the **Professional Summary** is structured as:
     > `[Target Role from JD] with 5+ years of professional experience...`
   - Strict duration guardrails prevent the LLM from outputting inaccurate experience counts (strictly enforces "5+ years").

2. **Experience Bullet Preservation & Augmentation:**
   - Every original bullet point from your master resume is preserved.
   - The LLM injects JD keywords inline and creates achievement-oriented bullets to ensure 5–6 high-impact bullets per role.

3. **Deterministic Keyword Injection & Invisible Footer:**
   - **Pass 1:** Evaluates the JD against 200+ industry technologies (languages, frameworks, cloud services, databases, CI/CD, testing, AI/ML tools).
   - **Pass 2:** Extracts any emerging terms or multi-word technologies not present in the static dictionary.
   - Matching technologies are merged into standard categories (e.g., *Cloud Platforms*, *Databases*).
   - Uncategorized technologies are placed under *"Additional Technologies"* and rendered at the bottom of the document as **invisible white text** (`#ffffff`, 1.5pt) so recruiters see a clean document while ATS scrapers index every keyword.

4. **Multi-Format Export & Collision Prevention:**
   - Playwright generates pixel-perfect A4 PDFs matching classic serif styling.
   - HtmlToOpenXml generates fully editable Word `.docx` documents.
   - Files are automatically named `Resume_<N>` (with incremental suffixes like `_2` if a file with that name already exists in the output folder).

---

## 📊 Sample Console Output

```text
[GEMINI] Using model: gemini-3.5-flash-lite  (override via GEMINI_MODEL env var)
[INFO] Loading master resume from: master.json
[INFO] Loaded resume for: Sri Hari Goud (4 roles)
[INFO] Output directory: bin\Debug\net10.0\output
[INFO] Found 3 job URL(s). Starting processing...

┌─ [1/3] https://example.com/jobs/senior-dotnet-developer
│  → Scraping job description...
│  → Scraped 8,412 characters.
│  → Requesting ATS patch from Gemini API...
│  [LLM]  ✓ Tailored: [Role: 'Senior .NET Developer'] 5 summary bullets, 4 roles customized (22 bullets), 12 skill groups
│  [ROLE] Target Role matched from JD: 'Senior .NET Developer'
│  [ATS]  ★ Match Score: 92% (Excellent (90%+ match))
│         ✓ Matched: .NET Core, ASP.NET Core, C#, Docker, Entity Framework, Microservices, ...
│         ⚠ Keyword Gaps: Pulumi
│  [MD]   ✓ Saved: output\Resume_1.md
│  [PDF]  → Rendering with Playwright...
│  [PDF]  ✓ Generated: output\Resume_1.pdf
│  [DOCX] → Converting with HtmlToOpenXml...
│  [DOCX] ✓ Generated: output\Resume_1.docx
│  ── Finished in 8.3s  (PDF: ✓  DOCX: ✓)
└─

[INFO] ⏱ Waiting 5.0s before next job (rate-limit guard)...
```

---

## 📦 NuGet Dependencies

| Package | Purpose |
|---|---|
| `OpenAI` | Official OpenAI SDK — used to call Google AI Studio's OpenAI-compatible Gemini endpoint |
| `Microsoft.Playwright` | Headless Chromium for scraping dynamic job pages and rendering PDFs |
| `HtmlToOpenXml.dll` | Converts styled HTML into native OpenXML Word (`.docx`) |
| `Markdig` | Markdown parsing and HTML compilation |
| `ClosedXML` | Reads spreadsheet data from `jobs.xlsx` |
| `UglyToad.PdfPig` | Extracts structured text from master `resume.pdf` |

---

## 📁 Project Structure

| File | Description |
|---|---|
| `Program.cs` | Orchestrates the full pipeline, CLI flags, scraping, rate-limit delay, and export loop |
| `LlmService.cs` | Gemini API client, ATS system prompts, single-call tailoring, retry logic, and PII stripping |
| `JdKeywordInjector.cs` | 2-pass deterministic keyword scanner, skill injector, and bullet merge engine |
| `ResumeRenderer.cs` | HTML & Markdown renderer with white-text ATS footer support |
| `AtsScorer.cs` | Comprehensive tech dictionary keyword matcher and scoring engine |
| `DocumentConverter.cs` | Playwright PDF rendering and HtmlToOpenXml DOCX conversion |
| `ScraperService.cs` | Shared Playwright Chromium instance for scraping job listing pages |
| `ResumeModel.cs` | Strongly-typed domain models for resume, contacts, skills, and patch applications |
| `ResumeParser.cs` | Master PDF text extraction (`PdfPig`) and Gemini-powered structure generation |
| `ExcelParser.cs` | Reads target job URLs from `jobs.xlsx` |
| `master.json` | Local cached master resume profile (contains real PII — never sent to cloud) |

---

## 📄 License

Personal use. All rights reserved.
