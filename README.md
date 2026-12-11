# WeekStride

WeekStride is a local-first desktop task planner for macOS and Windows. Plan your current week, multi-week cycle, calendar month, or custom period. Read and edit task details, checklists, and attachments directly in your workspace.

- **Focus on the current period.** See current commitments, unfinished work carried over from earlier plans, and tasks completed during this period. Review another period from the project tabs.
- **Read and edit tasks directly in the list.** Full-detail cards keep instructions, steps, notes, attachments, and dates in view. Choose a multi-column layout or collapse cards to their titles.
- **Organize work across projects.** Assign a task to a project, add multiple tags, and star it to surface it at the top of the list and in Starred tasks.
- **Connect AI tools and scripts through a local API on macOS.** Tools you authorize can manage tasks, projects, attachments, settings, and backups through an optional token-protected API.

Your work stays on your computer. Open it offline and move a copy of your tasks and attachments between macOS and Windows with a WeekStride backup. [Download WeekStride](https://github.com/zhutong1998/weekstride/releases/latest).

## Screenshots

![WeekStride task board on macOS in a three-column layout](docs/images/task-board.png)

*macOS task board with three columns and expanded details.*

![WeekStride on Windows with the sidebar, current period tabs, and inline task details](docs/images/windows-workspace.png)

*Windows workspace showing tasks from several projects, with steps and attachments on the cards.*

![A project in WeekStride for Windows with next week’s work and collapsed completion history](docs/images/windows-project.png)

*Windows project view showing starred tasks, next week’s plan, and completed work.*

![The macOS reminder editor with its calendar, quick date choices, and time controls](docs/images/macos-reminder-picker.png)

*On macOS, pick a date and time or start from a shortcut and confirm your selection.*

Screenshots use demonstration data.

## Who it is for

WeekStride suits people who handle many small pieces of work across projects and need to keep the operational context close to each task.

| Working pattern | How WeekStride supports it |
|---|---|
| Website or service operations | Keep certificate renewals, maintenance checks, deployment notes, and checklists grouped by project |
| Office and project coordination | Review current commitments alongside task instructions, supporting files, and follow-up dates |
| Recurring administration | Record each completed occurrence and create the next task for periodic reviews or maintenance |
| Independent technical work | Move between a hands-on task list and trusted scripts or AI tools using the same local work data |

WeekStride is designed for individual work. Use backup export and restore to move your work to another computer.

## Core workflow

### 1. Focus on the current period

Open **This period** in the sidebar to review commitments across projects. Unfinished tasks from earlier periods stay visible with an overdue planning indicator. Completed tasks appear below the remaining work for the period in which they were actually finished. In **All**, completed tasks are collapsed by default.

In **Settings → General → Work period**, choose one to four weeks, a calendar month, or a custom length of 1 to 365 days. Weekly cycles honor your chosen week start, and calendar months start on the first. Changing the cycle recalculates groups, counts, and completion history from the saved task dates.

### 2. Local API for AI tools and scripts on macOS

The local API lets a trusted tool work with the same projects and records you see in the app. A script can query the current period's tasks, an AI tool can add a follow-up with notes and steps, or an automation can complete a task after its work succeeds. The API also covers project and task editing, planning, attachments, settings, managed backups, and confirmed backup restoration.

There is no built-in AI provider or AI subscription in WeekStride. You choose the tool, enable the API manually, and supply its access token. The server listens only on the local loopback address; you can stop it or rotate the token from the app. Initial activation and macOS permission decisions remain under your control.

The API can read attachment contents and change work data, so its token should be given only to trusted tools. A cloud AI tool may send that data to its own service. The [API guide](docs/API.md) documents the complete operations, confirmation requirements, and limits.

### 3. Full task context, directly in the list

Full-detail mode displays each task's instructions, execution steps, notes, attachments, and dates together on its card. You can read and compare the working context while scanning the list, without opening individual task-detail pages. Text is editable in place; controls such as date pickers open only when you need to change their values.

Use one, two, or three columns, or an adaptive layout, to review several tasks at once. Titles-only mode is an optional compact view with details available on expansion. Tasks can exist without a project. Period filter selections are remembered by workspace. The macOS app also remembers each project’s display mode.

A file dropped onto a task becomes a local attachment copy, keeping the supporting material with the work across later reviews and recurring occurrences.

## Supporting choices

### Completion history and separate recurring occurrences

Finishing a task records what was completed and when. A recurring task produces a new occurrence while retaining the finished record. You can review actual completions for a working period even when those tasks were originally planned earlier.

This supports two separate questions during a weekly review: what still needs attention, and what was actually finished? Changing a recorded completion date does not silently rewrite the dates of a later recurring task.

### Independent plans, deadlines, and reminders

Some work belongs in the current plan before it has an exact deadline. Other work has a firm expiry date but can be handled on several different days. WeekStride records those decisions separately, so rescheduling your plan preserves the deadline and reminder.

## Plan work without losing the deadline

| Field | Purpose | Example |
|---|---|---|
| Planned date or period | When you intend to work on the task | Renew a certificate this week |
| Due date | When the work must be finished | The certificate expires at the end of the month |
| Reminder | When WeekStride should notify you | Three days before expiry, in the morning |
| Completion date | When the work was actually finished | Record Friday's deployment |

Selecting the current period or a future period reschedules the task. A whole-period plan becomes overdue after that period ends. A specific-date plan becomes overdue after that day.

Completed tasks remain available in history and below the pending tasks for their actual completion period. Completing some steps leaves the parent task open. Completing every step completes the parent, and completing the parent also completes its remaining steps.

Recurrence can follow the actual completion date or a fixed due-date schedule, using days, weeks, months, years, or a custom interval. For example, completing a task set to repeat every six months creates its next occurrence immediately. The previous record remains intact. The next task inherits details, notes, and attachments, resets its steps, and starts unscheduled.

## Example: keeping a domain certificate up to date

An operations task can carry the plan, the deadline, the procedure, and the next follow-up together:

1. **Give it a project.** Create a Website operations project and add a task such as Renew the example.com certificate.
2. **Plan the work.** Select **This week** or **This cycle**, depending on your work-cycle settings. Set the due date to the certificate's actual recorded expiry and add a reminder a few days beforehand.
3. **Keep the procedure on the card.** Add details about the deployment, then steps such as verify domain ownership, renew and deploy the certificate, and check HTTPS after deployment.
4. **Keep supporting material nearby.** Attach the renewal checklist and add notes about the last deployment. The card displays these alongside the steps and dates.
5. **Record the outcome.** Check off the steps or complete the parent task. WeekStride records the actual completion dates and keeps the finished task available in history and its actual completion period.
6. **Create the next occurrence.** With recurrence set to every six months after completion, finishing the task creates the next one. The new task keeps the procedure, notes, and attachments, resets step completion, and starts unscheduled.

The next due date and reminder are calculated from the recurrence rule. Check them against the renewed certificate's actual validity and adjust them as needed. When the next review approaches, assign that occurrence to a working period without changing the finished record.

## Everyday workflow

1. Create a project, or add a task without a project from All tasks.
2. Use the top plus button or `Command-N` on macOS or `Ctrl+N` on Windows to add a task. Pick its planned period and enter a title, details, notes, and steps.
3. Press Return to save the task. Use `Shift-Return` for a new line in details or notes, or to continue with another step. Clicking outside the task keeps your input in place.
4. Drop files from Finder or File Explorer onto the card, or use the attachment button. WeekStride stores its own copy and leaves the original file untouched.
5. Add a due date, reminder, or recurrence when needed. Date and time shortcuts stay in the picker until you confirm.
6. Complete the work and review its history. On macOS, use the feedback bar or `Command-Z` to undo supported operations.

Drag a task to a sidebar project to move it, or to All tasks to remove its project assignment. Drop it onto a sidebar tag to add that tag while preserving its project and other tags. Tags can also be added or removed on the task card. Deleting a tag keeps its tasks. Click the star on a task to prioritize it. Starred tasks appear first within the pending and completed sections, and the Starred tasks sidebar view shows starred work across periods.

Drop a task onto a period tab to reschedule it. Moving a task or changing its plan preserves its text, other dates, steps, and attachments. Recurring successors inherit their tags and starred flag.

Choose a tab layout from the display menu in the task toolbar:

- **Compact** wraps tabs onto additional rows. Swipe left or right over the task list with two fingers, or scroll horizontally with a supported mouse, to switch tabs.
- **Detailed** displays the selected year's cycles in one chronological row. The year menu starts at the current year and shows the number of unfinished tasks. Date labels use month and day. In the display menu, choose the full range, start date, or end date. Scroll the row horizontally or move the pointer to either edge to reveal more tabs.

On macOS, to reverse tab navigation, enable **Reverse horizontal swipe direction** in **Settings → Appearance & motion → List transitions**. The preference is saved and takes effect immediately for trackpad swipes and horizontal mouse scrolling.

Hovering reveals the card's action buttons without changing its height or moving the tasks below it. Unfinished text remains available as you scroll away and return; quitting or closing the window saves valid input and brings you back to any field that still needs correction.

## Appearance and settings

Both apps have settings for work cycles, appearance, language, reminders, and backups. The macOS settings also include local API controls and software updates.

- Follow the system appearance or choose light or dark mode; select from four text sizes.
- Use English or Simplified Chinese, with system, 12-hour, or 24-hour time formatting.
- Configure your work cycle. On macOS, enable launch at login and keep WeekStride in the menu bar. On Windows, you can keep it in the notification area.
- Set full details or titles-only mode, with fixed or adaptive columns. Narrow windows and larger text automatically reduce the column count.
- Choose a list transition effect or turn transitions off. The app respects the macOS Reduce Motion setting.

Reminders use operating system notifications while WeekStride is running. On macOS, allow notifications and use the pending-reminders view to review reached reminders. On Windows, the app shows reminders from the notification area.

## Data, privacy, and backups

WeekStride has no account, telemetry, built-in AI service, or cloud sync. Task content and attachments are stored locally. On macOS, open the data folder from Settings. On Windows, open `%LOCALAPPDATA%\WeekStride` in File Explorer.

The legacy data identifier is retained for compatibility:

```text
~/Library/Application Support/local.workledger/
  data.json       # Projects, tasks, and completion records
  attachments/    # Local attachment copies
  api-token       # Local API access token
  Backups/        # Safety copies created before restoring a backup
  APIBackups/     # Managed snapshots created through the local API
```

A `.workledgerbackup` folder contains task data and referenced attachments, excluding the API token and application preferences. Restoring a backup replaces the current work data after creating a safety copy. Export a backup before uninstalling or moving to another computer. Import the folder from the receiving app’s backup settings. The backup includes task content, projects, tags, dates, completion history, and referenced attachment files. Set preferences such as work-cycle length again on the receiving computer.

Data and backups are not additionally encrypted; they rely on your operating system’s account permissions and disk protection. Removing an attachment reference currently leaves the stored file in place to protect history and recurring tasks. Exported backups include only files still referenced by tasks.

On macOS, the local API is off by default and listens only on `127.0.0.1:18743`. The app must be running; closing its window can leave it running in the menu bar, while quitting stops the API. It supports reading and changing work, uploading and downloading task attachments, managing backups, restoring work data, and changing application or project-view settings. It has no arbitrary filesystem access. API bootstrap and macOS notification permissions still require the app UI. Once enabled, open `http://127.0.0.1:18743/` in a browser for a built-in English guide with curl examples and route reference; this static help needs no token, while all data and control endpoints remain authenticated. See the [local API guide](docs/API.md) for further examples, validation rules, and size limits.

Only share the API token with trusted tools: it permits changes to work data, attachment contents, settings, and backup restoration. WeekStride does not upload your work, but a cloud AI tool you authorize may send queried content to its own service.

## Install

Choose your platform from [GitHub Releases](https://github.com/zhutong1998/weekstride/releases/latest).

### Windows 11 (x64)

Download the Windows ZIP, extract the entire folder, and run `WeekStride.exe` inside it. The ZIP includes the .NET runtime. If Windows asks for WebView2, install the [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section). Keep the files beside the executable when moving or updating the portable app. The build is unsigned and may show a Windows SmartScreen prompt.

Windows shares the task workspace and backup format with macOS. The local HTTP API, in-app update checks, and workspace undo are currently available on macOS. To update on Windows, download a newer ZIP and open the app from its extracted folder.

### macOS

Requires **macOS 14 or later**. Download the **Apple Silicon** archive from [GitHub Releases](https://github.com/zhutong1998/weekstride/releases/latest), extract it, and move `WeekStride.app` to Applications. The download is ad-hoc signed. Apple notarization and Intel hardware verification are pending.

Install the Apple Silicon build with Homebrew:

```bash
brew tap zhutong1998/weekstride https://github.com/zhutong1998/weekstride
brew install --cask zhutong1998/weekstride/weekstride
```

In **Settings → About & Help → Software Updates**, you can check for updates manually or opt in to automatic checks and downloads. WeekStride verifies the archive against the SHA-256 digest published on GitHub. Use **Show Update in Finder** to extract it, quit WeekStride, and replace the app in Applications. For a Homebrew installation, run `brew upgrade --cask weekstride` to keep Homebrew's installation records in sync.

### Upgrading from WorkLedger

WeekStride retains the `local.workledger` bundle identifier and data directory, so existing tasks, attachments, preferences, and the API token remain available. The Homebrew cask name changes from `workledger` to `weekstride`. Export a backup, quit the old app, and replace it rather than running both app bundles at once. If removing a legacy cask, do not use `--zap`, which can remove application data and preferences.

## Build from source

### macOS

Use **Xcode 26 or later with the macOS 26 SDK**. The resulting app still supports macOS 14 and later. A paid Apple Developer membership is not required to build and run it on your own Mac.

```bash
git clone https://github.com/zhutong1998/weekstride.git
cd weekstride
```

Open `WorkLedger.xcodeproj`, select **WorkLedger → My Mac**, and press `Command-R`. Internal project and module names remain `WorkLedger`; the application is named WeekStride.

Alternatively, run these commands from the repository root:

```bash
# Build the native application
./scripts/build.sh

# Run data-layer, local API, and other tests
swift test
```

The app is built at `build/Build/Products/Release/WeekStride.app`. The SwiftPM executable product, `WeekStrideDev`, is intended for development and testing. Use the bundled `.app` for everyday use so system notifications have the correct application identity.

The build script uses local ad-hoc signing. It does not perform Developer ID signing or Apple notarization.

### Windows

Use Windows 11 x64 with the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and the [WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section). Run these commands from the repository root:

```powershell
dotnet run --project Windows/App/WeekStride.Windows.csproj
dotnet run --project Windows/Core.Tests/WeekStride.Core.Tests.csproj
dotnet publish Windows/App/WeekStride.Windows.csproj -c Release -r win-x64 --self-contained true
```

The Windows and macOS apps load the same bundled HTML, CSS, and JavaScript. Windows uses WinForms and WebView2. macOS uses SwiftUI and WebKit. The Windows CI job exercises the packaged executable in WebView2 and checks task creation, editing, navigation, moves, completion, and attachment backup recovery.

## Contributing

Issues and improvements are welcome. For interface reports, include your operating system version, display settings, steps to reproduce, and expected behavior. Remove real task content, attachments, and access tokens before sharing screenshots or examples.


## License

[MIT License](LICENSE).
