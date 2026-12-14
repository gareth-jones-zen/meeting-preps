# meeting-preps

A prep for each meeting worth one, written before it from everything since last time: your notes and
summaries, your email and Teams with that person, and the diary. Refreshed in the hour before if
something new has come in, and updated when a transcript lands that touches it.

```
meeting-preps plan
  PREP (4)
    Wed 11 Nov 10:00  Weekly 1-2-1 - Sam  [direct-report]
        written Wed 11 Nov 07:00 -> 2026-11-11-sam-jones-1to1-prep.md
  UNSURE (1)
    Thu 12 Nov 13:30  Quick catch-up: 1:1 with Kim Lee, who isn't in the settings
meeting-preps autostart on      # from now on, preps are written when they're due
```

It reads Microsoft 365 (calendar, mail and Teams) through Microsoft Graph, has Claude Code write each
prep, and runs on Windows (x64).

## Install

1. Download `meeting-preps-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/meeting-preps/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\meeting-preps`. The scheduled task (`autostart`) and any job queued at Claude's usage limit run the program from there.
3. Run the commands below from that folder, or add it to your `PATH`.

It holds two programs: `meeting-preps.exe`, for a console, and `meeting-preps-background.exe`, the same program with no window, which the logon task runs.

**To upgrade while the watcher runs:** rename `meeting-preps.exe` and `meeting-preps-background.exe` to `.old` (Windows lets you rename a program that's running, but not overwrite it), unzip the new release into the same folder, then run `meeting-preps autostart restart`. That stops the watcher, waits for it to exit and starts the new version, keeping the task as it was. Delete the `.old` files afterwards. If the old watcher hasn't exited after 30 seconds, nothing is started and it carries on as it was.

It needs **Claude Code** installed and signed in, on a plan that allows your mail and meeting content. It's heavy on usage (an Opus run per prep), so a prep that meets the usage limit is queued and written after the reset, with one notification per limit.

## Getting started

```
meeting-preps config      # create the settings file and say where it is
meeting-preps sign-in     # once: a browser opens to sign in to Microsoft (calendar, mail and chat, read only)
meeting-preps plan        # which meetings get a prep, and when; nothing is written
meeting-preps run --dry-run
meeting-preps autostart on
```

| Command | What it does |
|---|---|
| `plan [DATE] [DAYS] [--json] [--leave FIRST..LAST]` | which meetings get a prep, and when (default: from today, for `plan_days`, 5 days). `--from DATE` and `--days N` are DATE and DAYS by name; `--json` is for another program (see "For another program"). It writes nothing, not even the state file or the calendar copy (1.15.0; `context` and `prompt` too) |
| `run [--dry-run]` | refresh preps for meetings in the next hour, then write whatever is due, `concurrent_preps` at once (1.15.0) |
| `write DATE "<name>" [--out DIR]` | one prep now: the meeting that day with a person, or a series by subject. `--out` writes it into DIR instead, and doesn't run `after_write`: for trying a change without committing or queuing anything. `--leave FIRST..LAST` (also for `plan` and `prompt`) treats those days as your leave, to try a leave document: `write 2026-11-16 "Return pack" --leave 2026-11-09..2026-11-13 --out %TEMP%\try` |
| `update <transcript>...` | add "Update HH:MM" blocks to upcoming preps these transcripts touch |
| `hook` | the same, for a transcript tool's report on stdin (see Hooks) |
| `context "<name>"` | what a prep would see for this person: email, Teams, diary |
| `prompt DATE "<name>"` | the prompt a prep would be written from; nothing written, Claude not run. Need-to-know terms show as their aliases (see "Need-to-know terms") |
| `watch` | a run every few minutes in working hours; what autostart runs |
| `autostart on` / `off` / `status` | the watcher at every logon, and now; a change Task Scheduler refuses is one line ("Run `autostart on` again in a minute." where that may help) and exit 1 (1.14.2) |
| `ready [--json]` | the preps ready for the rest of today and the next working day, in one line for a morning briefing; no prep written (see "For another program") |
| `score PREP [--force]` | the scorecard for one prep, from its meeting's record (1.18.0; see "The review that runs itself"). Already scored, or never scored (`[score] skip_subjects` or `score: no`, 1.21.0), nothing happens unless `--force` |
| `review-stats [YYYY-MM]` | per kind, a month's scorecard numbers against the month before (default: last month), for the monthly review's `context_commands` |
| `mark-read FILE [--undo] [--dry-run]` | you've dealt with this draft (a document, a pre-read, or a prep from before 1.13.0): its `[DRAFT]` comes out, it's committed, and its review items are done (see "For another program") |

`--config FILE` names another settings file (or set `MEETING_PREPS_CONFIG`); `--version` says which build this is. Exit codes: 0; 1 when a run had failures or couldn't read the calendar; 2 for settings, sign-in, "no such meeting" and usage errors; 3 from `watch` when another watcher is already running for the same settings. `ready`: 0 with its line, 1 when the calendar can't be read and there's no recent copy, 2 for a sign-in, each said in one line. `mark-read`: 0 when marked (or already so), 1 when the file couldn't be changed, 2 for no such file, a file that isn't a prep, or no title to mark.

## Sharing settings with other tools: `base`

Several tools built on the shared library can keep their common settings in one file, named at the top of each
tool's settings with `base = "base-config.toml"` (relative to the settings file). Then:

- **the base's `[paths]` are variables for this tool's paths**: `ROOT = "%LOCALAPPDATA%/tools"` there lets this file
  say `log_file = "%ROOT%/meeting-preps.log"`. They're looked up before the environment;
- **its other settings that this tool knows and doesn't set itself are used**: typically `login_hint`, `tenant`,
  `msal_cache` and `time_zone` (this tool's `timezone`, which wins if both are given). This file's own value always wins;
- **a table such as `[git]` or `[review]` applies only if this file has that section too** (even empty), and its keys
  fill in the ones this file leaves out: a shared `repo`, `push`, `trailers`, queue `file` and `lock`, with `source`
  set here.

The loader is background-tools-lib's `PyCompat.BaseSettings`. A missing or unreadable base is a settings error.

## Settings

`%APPDATA%\meeting-preps\config.toml` by default. Everything about you lives here, not in the code:

```toml
base = "base-config.toml"   # optional: settings shared with other tools
me = "Alex Smith"                       # your name as calendar invites show it
email = "alex.smith@example.com"        # your address, for telling your mail from others'
org_domain = "example.com"              # optional: external mail counts only with someone from here on it
# login_hint, tenant, msal_cache        # optional: who signs in, the tenant, and where the sign-in is kept
# journal_file = "..."                  # optional: the shared activity journal (1.12.0; usually from the base file)
# settle_minutes = 5                    # optional: after a wake or logon, retry a passing failure quietly this long (1.14.0; 0 = off; usually from the base file)
workspace = "~/Documents/Notes"         # the folder Claude reads (read-only): notes, summaries, transcripts
output = "preps"                        # where preps are written (relative to workspace, or absolute)
history = "preps"                       # where earlier preps are found, searched recursively (default: output)
model = "opus"
owner = "Alex"                          # how prompts refer to you
house_rules = "prep-rules.md"           # optional: your rules for every prep (relative to this file; found in tiers, below)
single_topic_kind = "single-topic"      # optional: the kind for a meeting with someone listed that isn't their regular one (1.17.0)
after_write = ["powershell", "-File", "after-write.ps1"]   # optional: run after each file written (see Hooks)
first_thing_before = "10:00"            # meetings before this are prepped the previous working day...
day_before_at = "16:00"                 # ...at this time
on_the_day_at = "07:00"                 # everything else, on the day
refresh_within_minutes = 60             # the pre-meeting refresh, for 1:1s
concurrent_preps = 2                    # optional: preps written at once, 1 to 4 (1.15.0; 1 is one at a time, as before)
plan_days = 5                           # how many days `plan` shows (only the view: what gets a prep is the timings above)
leave_pattern = '^(\w+ )?(holidays?|annual leave|leave|bank holiday)\b'   # your own diary entries that mean leave
mail_skip_folders = ["junk email", "drafts", "outbox"]   # folder names (starting with) that are noise
noise_senders = ['receipts@shop\.example']   # optional: more sender patterns that are noise
noise_rules = "mail-triage.toml"        # optional: a mail-triage settings file; its delete rules mark noise
timezone = "GMT Standard Time"          # Windows time zone name, for the calendar (time_zone also works)
scopes = ["Calendars.Read", "Mail.Read", "Chat.Read"]   # optional: what to sign in for
calendar_cache_days = 3                 # in an outage, plan from the last good calendar read if it's this recent
calendar_cache = "calendar.json"        # optional: where that copy is kept (default: beside state_file, as <state>.calendar.json)
originals = "%LOCALAPPDATA%/my-tools/originals"   # optional, for a workspace without git: each file as written (see Committing and review)
state_file = "state.json"               # optional: the refresh and outage record (default: in %LOCALAPPDATA%\meeting-preps)
log_file = "meeting-preps.log"          # optional (default: in %LOCALAPPDATA%\meeting-preps)

[schedule]                              # when the watcher runs (the shared [schedule] settings, below)
every_minutes = 5
hours = "07:00-18:00"
days = "Mon-Fri"

[git]                                   # optional: commit each file written (see Committing and review)
repo = "."                              # the git repository's top, which the preps are in (relative to this file)
push = true
trailers = ["Co-Authored-By: Name <name@example.com>"]

[review]                                # optional: an item in a review queue for each draft written
file = "%LOCALAPPDATA%/my-tools/review.json"
source = "preps"
queue = "documents"                     # documents and pre-reads only (the default); "all": every prep, update and refresh too

[kind.direct-report]                    # one per kind
describe = "weekly 1:1 with {name}, who reports to Alex"
rules_file = "kinds/direct-report.md"   # or rules = "..."
# every_transcript = true               # any transcript can update it, not only ones they spoke in
# update_rules = "..."                  # extra rules when a transcript or message updates it (or update_rules_file)

[kind.direct-report-lead]               # a list of rules files is composed in order, the last winning (1.17.0)
describe = "weekly 1:1 with {name}, who reports to Alex and manages a team"
rules_file = ["kinds/direct-report.md", "kinds/direct-report-lead.md"]

[kind.single-topic]                     # single_topic_kind's: {usual} is the person's regular meeting, described
describe = "meeting with {name} that isn't their regular one ({usual})"
rules_file = "kinds/single-topic.md"

[kind.manager]
describe = "1:1 with {name}, Alex's manager"
rules_file = "kinds/manager.md"
companion = "{date}-{slug}-preread.md"  # a second document, written with the prep
companion_rules_file = "kinds/preread.md"
every_transcript = true
context_commands = [["powershell", "-File", "status.ps1"]]   # output added to this kind's context (see Hooks)

[person."Sam Jones"]
kind = "direct-report"
slug = "sam-jones"
file = "{date}-sam-jones-1to1-prep.md"   # their regular meeting's file; any other meeting with them is named for it
# always_day_before_at = "14:00"        # optional: overrides the usual timing
# single_topic_kind = ""                # optional: this person's own (overrides the top-level one; "" for their own kind)

[series."Team leads weekly"]            # group meetings, by exact calendar subject
kind = "leads"
file = "{date}-leads-prep.md"
members = ["Sam Jones", "Kim Lee"]      # whose speaking in a transcript updates this prep
chat = "Team leads"                     # optional: the Teams chat whose messages it reads
weekly = [{day = "Tue", start = "10:00", end = "11:00"}]   # optional: the usual slot, so a declined one still counts
# absorbs = "Leads pre-meet"            # optional: a same-day meeting folded into this prep; its recordings are records of this prep too (1.21.0)
# due_previous_working_day_at = "15:00" # optional timing overrides (or due_same_day_at)
# organiser = '^Sam Smith$'             # optional (1.19.0): only meetings this person organises (two meetings with one name)

[kind.weekly-update]                    # a document you write in a block of your own, not a meeting prep
describe = "weekly update, the team's section"
rules_file = "kinds/weekly-update.md"   # its whole brief: what to read, the shape, what to leave out
document = true                         # prompt is the rules plus the week's diary and email; no prep scaffolding
every_transcript = true                 # transcripts that land after it's written suggest changes

[series."Weekly update"]                # the subject of your own block for writing it
kind = "weekly-update"
own_block = true                        # only your own event with nobody else in it matches; no block, no draft
folder = "updates"                      # optional: where this series' files go, instead of output
file = "{week}.md"                      # filed under the coming Monday
due_same_day_at = "14:00"               # or an hour before the block, if that's earlier
# chat = "Team"                         # optional: the week's messages in this Teams chat are added too


[leave]                                 # optional: your own leave, for the leave documents below (these are the defaults)
min_working_days = 5                    # weekdays away (joined bank holidays counted, half days 0.5) before they're written
subjects = '^\s*(holiday\b|annual leave|on leave|summer holidays?)'   # your own entries (no one else invited) that mean leave
categories = []                         # or Outlook categories that do
min_hours = 6                           # an entry shorter than this is a half day
half_day = '\(half day\)'               # so is one whose subject matches
bank_holiday_subjects = '^\s*bank holiday\b'
bank_holiday_categories = ["Bank holiday"]
window_days = 42                        # how far either side of the days planned the calendar is read for leave

[kind.return]                           # a leave document: written around your leave, not for a meeting
describe = "return pack, for the first morning back"
rules_file = "kinds/return.md"
document = true
context_commands = [["inbox.exe", "due", "--days", "{days_away}"]]   # a leave document's commands get the period too

[series."Return pack"]                  # the name is what `write` takes; it matches no calendar event
kind = "return"
leave = "return"                        # the first working day back ("before": the last working day before)
folder = "reviews"
file = "{return_day}-return.md"         # {first_day}, {last_day} and {return_day} as well as {date}
# due_same_day_at = "07:00"             # default: the first run that day (before: 09:00)

[aliases]
"Sam J" = "Sam Jones"                   # other spellings calendar invites show
```

Paths may use `~` and `%VARIABLES%`. File names take `{date}` (the meeting's), `{slug}`, `{week}` (a weekly document's Monday: the meeting's day if it's a Monday, otherwise the coming one) and `{monday}` (the Monday of the meeting's own week: that day if it's a Monday, otherwise the one before); a leave document's also take `{first_day}`, `{last_day}` and `{return_day}`. A kind's rules can use `{name}` and `{slug}`, and also `{date}`, `{week}`, `{monday}` and `{file}` (where this one is written, relative to the workspace), such as `updates/whole-team/{monday}.md` for this week's page. A leave document's rules (and its `context_commands`' arguments) can also use `{first_day}`, `{last_day}`, `{return_day}`, `{before_day}` (yyyy-mm-dd), `{weekdays}` away and `{days_away}` (calendar days from the day before to the day back); its commands get them as `MEETING_PREPS_FIRST_DAY` and so on too.

**A kind's rules are where the judgement goes**: what to read, what to leave out, what shape the prep
takes. Write them as you'd brief a colleague, with the reason; a rule with its reason is one Claude can
apply sensibly to a case you didn't foresee.

### Rules in tiers (1.17.0)

Every rules file the settings name (`house_rules`, `rules_file`, `companion_rules_file`, `update_rules_file`) is
found in up to three tiers beside it, with background-tools-lib's `Tiers`: **`X.kit.md`** (a kit's base, replaced
when the kit updates), any **`X.<org>.md`** (an organisation's layer), then **`X.md`** (your own additions, which win
where they differ). Copies an update leaves (`.new`, `.local`, `.old`, `.bak`) are never tiers. **Your own file can be
missing if a tier of it exists**; a name with no tier at all is still a settings error. A file with no other tiers
reads exactly as before.

`rules_file` (and `companion_rules_file`, `update_rules_file`, `house_rules`) also take **a list, composed in order,
the last winning**: `rules_file = ["preps/direct-report.md", "preps/direct-report-lead.md"]` layers a format on
another, `["preps/leadership-group.md", "preps/smt.md"]` a series' own rules on a group format.

**In a prep's prompt the rules come in one block after the tool's own, lowest precedence first:** the kit's (house
rules, then the kind's), each organisation's (house, then kind), then yours (house, then kind). Each section is headed
by whose it is and which file. The sentence above the block says:

> The rules for this prep follow, lowest precedence first: the kit's base rules, then the organisation's, then
> {owner}'s own. Within each, the house rules (for every prep) come first and the rules for this kind of meeting win
> over them. Where two rules differ, the later one wins, and all of them win over the rest of this prompt except the
> title line and the italic line under it. A kit or organisation rule whose bold lead-in {owner}'s rules list under
> "Not for me" doesn't apply.

and a fixed line after it says that files the rules name (`prep-inputs.md`, say) have tiers too. **Until 1.17.0**
the kind's rules opened the prompt and the house rules came last, "which win where they differ from the above", so
house rules beat a kind's; now a kind's beat the house rules within a tier. An update or a refresh gets the house
rules alone, as before (in their tiers when they have them); a document's rules, a pre-read's and the update rules are
each one text, each tier under its heading. `meeting-preps prompt DATE "<name>"` shows the block as it will be sent.

### Meetings that aren't someone's regular one (1.17.0)

**A listed person's regular meeting** (an occurrence of a recurring series, or an event with no type, as in a
calendar copy from before) keeps the file name `[person]` `file` gives it. **Any other meeting with them** (a single
event: a topic of its own, a follow-on) is named for the meeting: `{date}-{their slug}-{topic}-prep.md`, the topic
being the subject in kebab-case ASCII with their name, your name and filler ("catch up", "1-2-1", "1:1", "meeting",
"call", "with", "re", "fw", "and") taken out, cut to about 40 characters at a word boundary; `{date}-{their
slug}-meeting-prep.md` when nothing else is left; a second the same day gets `-2`. It has no companion (a pre-read is
for the regular 1:1), and with `single_topic_kind` it takes that kind (the person's own `single_topic_kind` wins; `""`
keeps their kind). Until 1.17.0 every meeting with them was filed under the regular name, so a follow-on looked like
the weekly 1:1 to anything pairing preps with meetings.

**Every prep starts with frontmatter (1.17.0)** saying which meeting it's for, above the title and the italic line,
which are as they were:

```
---
event-id: AAMkAD...        # the calendar event's id (none for a weekly slot put back)
start: 2026-11-11T11:00    # local
end: 11:30
subject: Sam / Alex 1:1
kind: direct-report
person: Sam Jones          # or series: <subject>
regular: no                # only on a meeting that isn't their regular one
written: 2026-11-10T16:00
```

A series' prep that folds in a same-day meeting (`absorbs`) also says which, and when (1.21.0), so its records are the
prep's too; and `score: no`, added by hand, keeps a prep from ever being scored (see "The review that runs itself"),
and is kept if the prep is written again:

```
absorbed: Leads pre-meet   # the folded-in meeting's subject
absorbed-start: 10:00
absorbed-end: 10:30
score: no                  # by hand: never scored, asked about or given a notes file
---
```

**Anything that pairs a prep with its meeting (a transcript, a summary, a review) should read this, never the file
name.** A document (a weekly update, a leave pack) and a pre-read have none: they're posted or sent. A prep's earlier
preps are found by its person's own file pattern, with `{slug}` as theirs (until 1.17.0 a `{slug}` pattern matched
anyone's).

### `[leave]`: what counts as your leave (1.10.0)

`subjects`, `categories`, `min_hours`, `half_day`, `bank_holiday_subjects` and `bank_holiday_categories` are
background-tools-lib's shared leave settings: see its README, "`[leave]`: the shared leave settings". With `base`, a base
file's `[leave]` can hold them once for every tool that reads leave (meeting-preps, calendar-out-of-office,
calendar-work-location), so they agree on the days away and the day back; keep a `[leave]` here (even empty) for this
tool's own `min_working_days` and `window_days`, which the base fills in around.

### `[schedule]`: when the watcher runs (1.9.0)

The shared scheduling settings from background-tools-lib (its README, "[schedule]: the shared scheduling settings"), the
same keys in every tool. meeting-preps is a watcher: it starts at logon and keeps running, so `every_minutes` is how often
it runs, and `hours` and `days` when; `daily_at` and `after_unlock_minutes` don't apply. **Defaults:** every 5 minutes,
07:00-18:00, Mon-Fri. The watcher re-reads its settings at each run it makes, so a change takes effect from the next run
(the interval to the one after it); no re-registering is needed. `autostart status` says if the registered task no
longer matches the settings.

**Until 1.9.0** these were `[watch]` `every_minutes`, `hours` and `weekdays` (`weekdays = false` is `days = "Mon-Sun"`).
They're still read, and the watcher logs once at start that they're the old form; a file with both is refused.

## How it works, and why

Each point came from a prep engine that ran daily for a month before this tool was made from it.

- **Which meetings:** a 1:1 is a meeting with exactly one other person (rooms don't count); people you've listed get a prep, anyone else is "unsure" and is never guessed. Group meetings get one only as a named series. **Nothing on your leave days**, read from your own diary entries named as leave.
- **When:** a meeting before `first_thing_before` is prepped the previous working day at `day_before_at`; the rest at `on_the_day_at`. A person or series can override that, such as a manager's prep written the afternoon before so its pre-read can go out.
- **Series are prepped even when you've declined:** you may still raise or pass something on through someone who's there. Declining takes it out of your calendar, so its usual `weekly` slot puts it back.
- **A watcher, not scheduled triggers.** A single 07:00 run missed while the laptop slept was never caught up; the fix was a 15-minute repeat, fixed times, a logon trigger and an unlock trigger. A loop that carries on when the laptop wakes needs none of that. One watcher per settings file; a failure is notified only after three in a row (a sign-in problem at once); it logs `alive` hourly.
- **Quiet just after a wake (1.14.0).** In the first `settle_minutes` (default 5, top level or from the base file; 0 turns it off) after the laptop wakes or you log on, the network, the sign-in and other programs' file locks often aren't ready. A pass, or one prep's write, that fails that way is logged as held ("settle: held, not notified: ...") and tried again in 15 seconds, then every 30, inside the loop; the first try after the window is the last, and its failure is handled as before, with "(also failing since 08:44, just after waking)" on the line. Graph throttling (a 429, or a 503 with a Retry-After) is held the same way (1.14.3): every tool runs at once on a wake. Email and Teams are read inside a prep, where a failure is a gap rather than an error, and a calendar that can't be read is planned from its copy, so a throttle is held only when the calendar can't be read and there's no recent copy (the read's failure is inside the error). From 1.14.4 at most three Outlook requests are in flight at once across all the tools (background-tools-lib's cap; Exchange allows about four per app per mailbox): the calendar view and the email reads (inbox, sent items, folder names) each wait for a slot, held for the call alone (a wait over 5 seconds is logged; after 2 minutes the call goes ahead anyway); Teams chats aren't capped. At any other time nothing changes. A held line is the retry working, not a fault. The state file and the calendar copy are replaced through background-tools-lib's AtomicFile, so a lock that outlasts its retries names the file.
- **Claude Code run directly, not through npm's shim (1.14.0).** `claude.cmd` is read and the `claude.exe` it names is run. While Claude Code updates itself the shim can be there without its exe, which cmd.exe reported as `'"...\npm\\node_modules\...\claude.exe"' is not recognized` and failed an update (2 Dec 2026); now the run waits (up to two minutes) for the exe to come back. Since 1.14.1 this is background-tools-lib's own `ClaudeRunner.Which` (moved there from this tool, so every tool that runs Claude Code has it).
- **Email in full for a 1:1** (quoted history cut, forwards kept whole, capped), because a prep that saw only an email's first line missed its point. **Since 1.15.0 the fortnight's mail is listed without bodies**, and only the emails kept (with that person, not noise) have their body read, one request each: a list with every body in it took 20 seconds or more. A body that can't be read leaves that email's first lines, and the log says so. Deleted Items counts, as people delete mail once read. Noise drops out: meeting responses, automated senders, and anything your [mail-triage](https://github.com/gareth-jones-zen/mail-triage) rules would delete (`noise_rules`).
- **Teams:** your 1:1 chat with them and small group chats you share. A prep once missed a live problem posted in a small group chat the afternoon before. **Every page of your chats is read (1.15.0), up to 1,000**, once a run and shared by its preps; until then only the 50 most recent were, so a quiet 1:1 chat could be missed. **Each message as plain text, capped as an email body is (1.12.1):** HTML entities decoded, up to 2,000 characters, ending " […cut]" when it was longer; once 40,000 characters of messages are in, older ones are capped at 500, still marked. Until then every message was cut at 500 characters without a marker, so a prep quoted half a sentence as if it were the whole.
- **Kept current.** When a transcript lands (`update`, or `hook`), upcoming preps get an "Update HH:MM" block if that person spoke. In the hour before a 1:1, email and Teams since the prep was written are checked once. A problem emailed an hour before a meeting otherwise only reaches it if someone happens to look.
- **The tool's own rules are general lessons:** timings that add up to no more than 80% of the meeting; dates as dates, never "today", because a prep may be read the day after it's written; quote only transcripts actually read; cite a note's whole line, caveat included. Your rules win where they differ (see "Rules in tiers").
- **A document kind is for writing, not meeting.** A weekly update written in your own Friday block isn't a prep: there's no one to meet, no previous prep with them, no pre-read. Its prompt is its rules, whole, then the week's diary (from the Monday of the block's week) and email from that Monday (one line each: subject, people, first line; the same mail as a prep sees), plus the series' Teams chat if it names one. Claude reads the workspace itself, as for a prep. House rules aren't added: they're for preps, so a document's rules carry everything it needs.
- **`own_block` series:** an event of your own with nobody else invited gets nothing ("your own block") unless a series names its subject. Marked `own_block`, the series matches only such a block (yours, nobody else in it): the same subject with other people in it is classified like any other meeting, and a block shown as free is still written for. There's no `weekly` slot to put it back: no block (on leave, say) means no draft. **It stays worth writing for the rest of its day**: you may write in it later, and a run that wakes after the block started (after a usage limit, say) still writes it. Later transcripts that day still update it.
- **Two meetings with one name: `organiser` (1.19.0).** A series matches by its exact subject, so a colleague's meeting with the same name (or one differing only in case, which is all that keeps them apart) can be claimed by your series. `organiser = '^Sam Smith$'` on a series makes it claim only an event whose organiser's display name or email address the pattern finds: a regular expression, Python-style like the tool's other patterns, case ignored, either one matching being enough (as meeting-summaries' `[[share]] organiser` and teams-transcripts' naming rules decide it, so the three tools agree on which meeting is which). Any other event with that subject is classified as any other meeting, and the skip says why: `group, 5 people (not the Team catch-up series: organised by Kim Lee)`. **An event with no organiser is never claimed**, except the series' own `weekly` slot put back after a decline, which is the series' by construction; a slot is put back unless a row *of the series* is there that day, so another organiser's meeting with the same subject doesn't hide a declined one. Refused when the settings load: on a `leave` or `monthly` series (no meeting to match), on a person, a pattern that isn't valid (naming the series), and `organizer`, with "did you mean organiser?", since an unknown setting is otherwise ignored. A series without it matches exactly as before, and `write`, `absorbs` and the series' name in plans and frontmatter are unchanged. If the meeting is handed to someone else, the prep stops, and `plan` says whose it is now.
- **Leave documents (1.7.0): a series with `leave` is written around your own leave, not for a meeting.** Three weeks away is the case it's for: the automations keep working, but nothing tells you on the first morning back what happened, and nothing reminds you on the last day what's set to happen while you're gone. `leave = "return"` is written on the first working day back (at the first run, unless `due_same_day_at` says later), `leave = "before"` on the last working day before (09:00 by default), each for leave of at least `[leave] min_working_days` weekdays. **What counts as leave is background-tools-lib's CalendarDays**, the day rules [out-of-office](https://github.com/gareth-jones-zen/out-of-office) uses, so the two agree on the days away and the day you're back: your own entries (no one else invited) matching `subjects` or `categories`, covering `min_hours` of the day or all of it (a shorter one, or one matching `half_day`, is half a day); weekends and bank holidays (`bank_holiday_subjects` or `_categories`) join the days either side, and a bank holiday counts as a day away. (The leave days on which no prep is written are still `leave_pattern`'s, as before.) The calendar is read `window_days` either side for this, with its categories and only what the day rules read, once an hour (the copy is kept in the state file). **Since 1.15.0 that read covers a fixed window**, from `window_days` before today to `window_days` after the eighth day ahead (or `plan_days`, if longer), so the watcher, `ready` and `plan` share it; until then each span planned was a read of its own. A span outside the window (a `plan` weeks ahead) is read for itself and not kept. **A leave document goes first in a run**, ahead of other preps due, unless a meeting starts within the hour. Its prompt is its rules, the period, the diary with all-day entries and declined meetings (the return: the first week back; before: from that day to a week after the return, so leave cover and what's been declined show) and email headlines (the return: everything since the last working day before; before: the last 14 days); the return pack is told where the before-you-go pack is, and the other way round. `write`, `plan` and `prompt` take `--leave FIRST..LAST` to try one on days that weren't leave.
- **Two preps at once (1.15.0).** A morning with eight preps took a quarter of an hour, one after another, while a refresh due before a 9:00 meeting waited behind them. Now `concurrent_preps` (default 2, up to 4) are written at once, and **refreshes come first**: each run checks them before the first prep, and again between preps, so a refresh never waits for the batch. Only Claude's writing runs side by side: each prep's file, commit, review item, journal line and `after_write` happen one at a time, a commit holds only its own files, and the state file is saved by one thread at a time. A prep is never written twice: each holds a lock on its file name, across processes, and a file that's there is left alone. **At Claude's usage limit with two running**, the one that finished is written, nothing new starts, one `run` job is queued for after the reset (claude-headless) and one notification given. Set `concurrent_preps = 1` for the old behaviour. Microsoft 365's limit is shared as before: at most three Outlook requests at once across every tool.
- **Documents one after another (1.16.0).** A weekly update and a weekly review due in the same run (any Friday catch-up after both are due writes both) were written side by side, so the review, which reads the week's update, said it was missing when it wasn't. Now only the first document due in a run goes beside the preps; each of the others is written after everything before it, in the run's order (a meeting's start), so a later document can read an earlier one.
- **The log says what Graph did (1.15.0).** The Graph client's retries, slow calls and waits for an Outlook slot are logged, indented under the run that made them, and every run ends with one line: `run: done in 41.2 s: 3 written` (or `1 failed`, or `stopped at the usage limit`). **From 1.15.1 that time is the run's time awake** (background-tools-lib's `AwakeClock`; a wall-clock difference counted a weekend asleep as part of the run, as the other tools' "took 127908.8s" showed on 6 Dec 2026), and a run the machine slept through says so on the end: `run: done in 41.2 s: 3 written, plus 35 h 31 min asleep`. The number keeps its place, with no sleep the line is as before, and a line with "asleep" in it is approximate (up to 15 s of each sleep counts as awake). **A 401 gets one fresh token and one more send (1.15.1, the library's):** a token is checked and then used, and a run suspended between the two woke and sent one hours expired (Graph 401 "Invalid token lifetime"); now the Graph client drops the held token, asks for a new one silently and sends the same request once more, logged as `Graph 401 (InvalidAuthenticationToken: Invalid token lifetime.): token renewed, sending again`, once per call. With no new token to be had, or a 401 again, the first 401 fails as before; it never opens a browser, and the client refuses an address with a control character in it before anything is sent. The calendar copy is rewritten only when the calendar has changed, or once an hour to keep its time current, and `plan`, `context` and `prompt` write nothing at all.
- **Claude only reads**, with read-only tools in your workspace and no connectors; this tool writes the files.
- **`[DRAFT]` means something waits on you, so a prep doesn't have it (1.13.0).** A prep is only to be read: it starts `# ` and its title, with the italic "Written automatically" line under it, so where it came from is still plain, and a change you want is just an edit. A document (a weekly update, a leave pack) and a pre-read do something only once you've acted on them, so they start `# [DRAFT]` until you have (take it out by hand, or `mark-read`). If the model puts `[DRAFT]` on a prep's title anyway, it's taken out. **A document or a pre-read is never written without it** (1.13.1): tools that post files refuse one marked `[DRAFT]`, so the marker is what stops a draft going out unchecked; if the reply's title lacks it, it's added, and the log says "the document's (or pre-read's) title had no [DRAFT]: added". Until 1.13.0 every prep started `# [DRAFT]`.
- **A Microsoft 365 outage doesn't stop it.** On 13 Nov 2026 Graph returned 502s all morning, and every prep failed, one notification each. Now each run keeps a copy of the calendar it read; when the calendar can't be read, it plans from that copy (no older than `calendar_cache_days`) for the days the copy covers. Email, Teams, the diary and `context_commands` each degrade on their own, and a source that has failed isn't asked again in the same run. **A prep written without something says so in a line under its title**, such as *"Microsoft 365 unavailable (HTTP 502 Bad Gateway): email and Teams not read. Written from the calendar as read Thu 12 Nov 17:03; meeting changes since may be missing."* The pre-meeting refresh waits for email and Teams to come back rather than checking half. **One notification per outage**, when the first degraded prep is written or a third run in a row meets it; the outage ends once everything that failed has been read again. A prep still fails, and is still notified, for its own reasons: Claude failing, or the file. With no calendar and no recent copy, the run can't plan, and the watcher's "couldn't run" says so after three runs.

## The review that runs itself (1.18.0)

With **`[score]`** on, each prep is compared with what its meeting actually covered, and the next one learns from it.
Nothing here notifies: what needs you is a review item, and the rest is committed.

```toml
[score]
enabled = true                           # default false: none of this happens
# kinds = ["direct-report", "leads"]     # which kinds are scored (default: every kind that isn't a document)
# folder = "preps/scorecards"            # default: <output>/scorecards; inside the workspace
# group_never_terms = ["..."]            # still read beside the outbound guard's terms (see "Need-to-know terms")
# days = 7                               # how far back a meeting is still scored (1-31)
# model = "sonnet"                       # the scorecards' model (default: the preps')
# skip_subjects = ['\bperformance review\b']   # meetings never scored, asked about or given a notes file (1.21.0)

[kind.direct-report]
records = ["team/{slug}/one-to-ones/{date}*.md", "team/{slug}/one-to-ones/summaries/{date}*.md"]
# words = 900                            # a prep over this many words is flagged (optional)
# top_words = 120                        # its first "## " section over this many is flagged (optional)
# ask_if_unrecorded = true               # default: an unrecorded meeting is asked about once (false: "covered unless noted")
```

**`records`** says where a kind's meetings are recorded: patterns relative to the workspace, `*` within one folder or
name, `{date}` the meeting's day and `{slug}` the person's (a series': its `slug`, else its name in kebab-case). A file
with speaker turns is a transcript; anything else is a summary or notes. A kind with no `records` isn't scored.

1. **A scorecard for each recorded meeting.** A meeting is paired with its prep through the prep's frontmatter, never a
   file name. When its meeting has ended and a transcript is there, one `score <prep>` job goes on the Claude job queue;
   with only a summary or notes, it waits until the next working morning (`on_the_day_at`), in case the transcript is
   still coming. The job writes `<folder>/YYYY-MM/<the prep's name>`: frontmatter (`prep`, `start`, `end`, `subject`,
   `kind`, `person` or `series`, `scored-from`, `records`, `scored`, `prep-words`, `planned-minutes` and the counts
   `items`, `discussed`, `they-raised`, `missed`, `missed-in-sources`, `reference-used`, `owed-raised`,
   `trap-breaches`, `contradicted`, `real-minutes`), then each prep item (discussed, who raised it, roughly when), what
   the meeting covered that the prep lacked (and whether its sources had it), reference that came up, owed items,
   trap breaches, the length, and what the meeting contradicted. It's committed (`Scorecard for the <subject> prep,
   <when>`) and **nothing is queued or notified**. Documents, leave documents and a meeting you declined
   (`attending: no`) aren't scored. When someone has two meetings that day, a transcript whose recording started
   outside this one is left out, and so is a summary or notes that don't name their transcript. If Claude finds the
   records aren't of this meeting, it's logged and left.

   **A meeting a prep folds in (`absorbs`, 1.21.0)** is recorded for it too: its records are its own series' kind's
   `records`, filled with that series' slug (no setting of their own; patterns your kind lists as well are merged, a
   file listed once). A transcript of it counts if its recording started from 30 minutes before `absorbed-start` to
   `absorbed-end` (or its start isn't known), and a summary or notes if they name such a transcript or none. If the
   folded-in subject isn't a `[series]` here, only the prep's own records count (logged once). **A transcript of the
   meeting itself still queues the score at once; a record of the folded-in meeting alone waits until the next working
   morning.** Then, if the meeting itself still has no record and its kind asks, it's asked about once (the item says
   the folded-in meeting's record is in, and has `absorbed`), and the score is held until its notes land or the
   morning after, whichever is first, and then written from what there is. The scorecard's prompt names both meetings
   (the records may be of either), its planned minutes are the two together, and its frontmatter gains `absorbed`.

   **Meetings never scored (1.21.0): `[score] skip_subjects`**, a list of subject patterns (Python-style, case
   ignored, found anywhere in the subject), and **`score: no`** in one prep's frontmatter. A prepped meeting either
   leaves out is never queued, asked about or given a notes file, whatever its kind: a performance review or an HR
   meeting, whose record is a personnel record kept elsewhere, held in a one-off slot or the regular 1:1 retitled. The
   log names the prep's file, never the subject (`score: <file>: excluded ([score] skip_subjects)`), once. The checks
   without a model still run on its prep (they read only the prep). `score <prep>` refuses it, saying why, unless
   `--force` (your explicit call); `review-stats` leaves it out of Preps. A pattern that doesn't compile, or an empty
   one, is refused when the settings load.
2. **Checks without a model**, after each prep (not a document) is written: words over the kind's `words`; the first
   `## ` section over `top_words`; table rows (by their first cell) in this prep and the two before it; a
   need-to-know term in a series' prep, from the outbound guard's tiers (the item gives the alias and line numbers,
   never the term), or a `group_never_terms` term. And each run: a prep for a
   meeting still to come that the calendar no longer has. **Each kind of breach is one `prep-check` review item**
   (`check`: `words`, `top`, `carried`, `never-terms` or `no-meeting`; `title`; `preps` and `details`, a line each),
   whose lists grow while it's open; each breach is raised once. Headings no rule asks for aren't checked: the rules
   are prose, so it couldn't be done reliably.
3. **The next prep reads the last scorecards.** A prep's prompt names the last three scorecards for its person or
   series, with a fixed line: let what those meetings took up shape this prep, and treat a finding more than a month
   old as expired unless this month's material still shows it.
4. **A meeting with no record by the next morning** is asked about once, if the calendar shows it happened: an
   `unrecorded` review item with `meeting`, `start`, `prep`, `title` ("What was covered in ...? It wasn't recorded"),
   `question` ("What was covered, and what did they raise?") and `notes`, a file beside the kind's first records
   folder (`<folder>/<date>-notes.md`). Save the answer there and it's scored like a summary. A kind with
   `ask_if_unrecorded = false` is never asked: its meetings count as covered unless noted.
5. **A monthly review of preps** is a monthly document series: `monthly = true` on a series of a document kind,
   written on the first working day of each month at `due_same_day_at` (07:00 by default), caught up for a week if
   missed, with `{month}` (this month) and `{last_month}` in `file`, `folder` and the rules. `queue_type` on its kind
   names its review item (`prep-review` rather than `prep`). `review-stats` gives the numbers for its
   `context_commands`:

   ```toml
   [kind.prep-review]
   rules_file = ["preps/prep-review.kit.md", "preps/prep-review.md"]
   document = true
   queue_type = "prep-review"
   context_commands = ["meeting-preps review-stats {last_month}"]

   [series."Prep review"]
   kind = "prep-review"
   monthly = true
   folder = "reviews/prep-review"
   file = "{last_month}.md"
   ```

**When it runs:** the watcher's `run` sweeps the last `days` of preps after its writes, and the **`hook`** does too
(without the calendar), so a transcript that lands queues its scorecard in seconds, behind its update. Each scorecard
is one headless run, and each monthly review one more. A prep declined since it was written carries `attending: no`
in its frontmatter.

## For another program: `plan --json`, `ready` and `mark-read` (1.11.0)

For a page that shows the coming meetings and their preps, a morning briefing's line of preps ready, and a way to say
you've dealt with a draft.

**`plan --json`** prints the plan `plan` shows, every meeting in the same order, as JSON (UTF-8, characters as they are;
the log's lines go to stderr, so stdout is the JSON alone; with no meetings it's still JSON, with `"meetings": []`). It
takes the same range: `plan --from 2026-11-11 --days 2 --json`, or `plan 2026-11-11 2 --json`, or neither for today and
`plan_days`. **Every time has its UTC offset in the settings' `timezone`**, so a summer meeting is `+01:00` and a
winter one `+00:00`. The names are fixed; fields may be added.

```json
{
  "generated": "2026-11-11T08:00:00+00:00",
  "from": "2026-11-11",
  "days": 2,
  "timeZone": "GMT Standard Time",
  "calendarFrom": null,
  "meetings": [
    {
      "start": "2026-11-11T11:00:00+00:00",
      "end": "2026-11-11T11:30:00+00:00",
      "subject": "Weekly 1-2-1 - Sam",
      "series": null,
      "attendees": ["Sam Jones"],
      "organizer": "Alex Smith",
      "online": true,
      "joinUrl": "https://teams.microsoft.com/l/meetup-join/...",
      "location": "Room 4",
      "link": "https://outlook.office365.com/owa/?itemid=...",
      "decision": "prep",
      "kind": "direct-report",
      "with": "Sam Jones",
      "notAttending": null,
      "prep": {
        "path": "preps/2026-11-11-sam-jones-1to1-prep.md",
        "exists": true,
        "draft": false,
        "read": true,
        "writtenAt": "2026-11-11T07:00:12+00:00",
        "updates": 1,
        "queued": 0,
        "updatedSinceRead": false,
        "updatedAt": "2026-11-11T09:12",
        "plannedFor": "2026-11-11T07:00:00+00:00",
        "previous": "preps/2026-11-04-sam-jones-1to1-prep.md"
      },
      "skip": null
    },
    {
      "start": "2026-11-11T14:00:00+00:00",
      "end": "2026-11-11T15:00:00+00:00",
      "subject": "All hands",
      "series": null,
      "attendees": ["Sam Jones", "Kim Lee"],
      "organizer": "Kim Lee",
      "online": false,
      "joinUrl": null,
      "location": null,
      "link": "https://outlook.office365.com/owa/?itemid=...",
      "decision": "skip",
      "kind": null,
      "with": null,
      "notAttending": null,
      "prep": {"path": null, "exists": false, "draft": false, "read": false, "writtenAt": null, "updates": 0,
               "queued": 0, "updatedSinceRead": false, "updatedAt": null, "plannedFor": null, "previous": null},
      "skip": "group, 3 people"
    }
  ]
}
```

- **`generated`** is when it ran; **`calendarFrom`** is when the copy of the calendar it planned from was read, in an
  outage (null when it read the calendar live).
- **A meeting:** `attendees` are the other people (not you, not rooms); `online` and `joinUrl` say whether it's a Teams
  meeting and how to join it; `link` opens it in Outlook. `decision` is `prep`, `unsure` (a 1:1 with someone the
  settings don't name) or `skip`, and **`skip` is why it gets no prep** (null when it gets one). `kind`, `with` (the
  person, for a 1:1) and `notAttending` (a series you've declined) are as `plan` has them. A meeting with another
  folded into its prep has `absorbed` (`subject`, `start`, `end`); a leave document has `leave` (`first`, `last`,
  `back`, `weekdays`) and no attendees.
- **`prep`** is always there, with the same keys (a meeting with no prep has `path` null): `path` is where it is or
  will be, relative to the workspace; `exists`; **`draft`** (its title has `[DRAFT]`, or its frontmatter `status:
  draft`) and **`read`** (it exists and isn't a draft: since 1.13.0 a prep is read from the start, and only a document,
  a pre-read or an older prep is a draft); `writtenAt` (when it was first written: the earlier of the file's creation
  and modification times); `updates` (its "Update HH:MM" blocks); **`updatedAt`** (1.13.0: when the newest of those
  went in, as local `yyyy-MM-ddTHH:mm`, or null if there are none); `queued` (its open items in the review queue);
  **`updatedSinceRead`** (read, but an update or refresh has been added since: an open `update` or `refresh` review
  item names it, which only `[review] queue = "all"` raises; with the default, use `updatedAt`); `plannedFor` (when
  it's due to be written) and `previous` (the earlier prep it's modelled on). A prep with a companion (a pre-read) also
  has `companion`, with the same file keys. `draft`, `read` and `updatedSinceRead` stay for the pages that read them.
- **`updatedAt`'s day:** a block names only its time ("Update 09:12"), so its day is the latest one on which that time
  isn't after the file's last change or the meeting's start, whichever is earlier (updates go in up to the start, and
  the file changes as each goes in). An edit of your own on a later day, before the meeting, moves it to that day.

**`ready`** is the line for a morning briefing: the preps that are there for meetings still to come today and on the
next working day (Monday, on a Friday; bank holidays aren't known), preps and pre-reads only (a document is a draft,
and the review queue's). Today's are named with their times, the next working day's counted, and any with an update
since it was written is named with the newest update's source (a transcript, or email and Teams) and time:

```
Preps ready: today 2 (Weekly 1-2-1 - Sam 11:00, Pat 1:1 14:00 + pre-read); Mon 16 Nov 3. Updated since written: Weekly 1-2-1 - Sam (transcript, 09:12).
No preps ready for the rest of today or Mon 16 Nov.
```

"today none" or "Mon 16 Nov none" when one of the two has none; in an outage it plans from the last good copy of the
calendar, as `plan` does, and ends "(From the calendar as read Fri 13 Nov 07:00: meeting changes since may be
missing.)". With no calendar and no recent copy, it's one line, `Preps ready: unknown, calendar unavailable (...)...`,
and exit 1. **`ready --json`** is the same, for a page:

```json
{
  "generated": "2026-11-13T09:00:00+00:00",
  "calendarFrom": null,
  "today": {"date": "2026-11-13", "preps": [
    {"subject": "Pat 1:1", "start": "2026-11-13T14:00:00+00:00", "kind": "manager", "with": "Pat Boss", "series": null,
     "path": "preps/2026-11-13-pat-boss-prep.md", "preread": "preps/2026-11-13-pat-boss-preread.md", "updates": 2,
     "updatedAt": "2026-11-13T08:40", "updateSource": "transcript", "updateFrom": "team pat-2026-11-12"}]},
  "next": {"date": "2026-11-16", "preps": []},
  "text": "Preps ready: today 1 (Pat 1:1 14:00 + pre-read); Mon 16 Nov none. Updated since written: Pat 1:1 (transcript, 08:40)."
}
```

`start` has its UTC offset, as in `plan --json`; `updatedAt` is local, as there; `updateSource` is `transcript` or
`email and Teams`, and `updateFrom` what the block says it was from. With `--json`, an error line goes to stderr, so
stdout is only ever JSON. It reads the calendar and the preps' files, and writes no prep; like a run, it keeps the
calendar copy and the leave read in the state file, so a briefing's `ready` in an outage has a copy to fall back on.

**`mark-read FILE`** is you having dealt with a draft: a document, a pre-read, or a prep written before 1.13.0 that
still says `[DRAFT]`. FILE is a path from the current folder, the workspace or the output
folder (`mark-read preps/2026-11-11-sam-jones-1to1-prep.md`), and must be a `.md` file in the workspace, the output
folder or a series' folder. Then:

1. **The draft marker comes out**: `# [DRAFT] Weekly 1-2-1 - Sam` becomes `# Weekly 1-2-1 - Sam`, and a frontmatter
   `status: draft` (which this tool doesn't write, but a document you've given frontmatter may have) becomes `status:
   read`. Nothing else in the file changes: not its line endings, its byte order mark or its creation time.
2. **The file alone is committed** (with `[git]`), as the tool commits its own writes: `Mark
   2026-11-11-sam-jones-1to1-prep.md read`, then "Done by meeting-preps mark-read (tools/meeting-preps.toml).", your
   trailers, and a push with `push = true`. Any edits of your own in that file go into the same commit; nothing else
   is swept up. Without git (or `[git]`), the file is marked and nothing is committed.
3. **Its review items are done** (with `[review]`): this tool's items whose `files` name it, each once every file it
   names has been read, so a prep and its pre-read, queued together, are done when both are.

Already read, it changes nothing and still clears its review items: so after an update to a read prep, `mark-read`
again says you've read the update. **`--undo`** puts the marker back (`[DRAFT]` at the start of the title, or `status:
read` back to `status: draft`) and commits that; the review items stay done. **`--dry-run`** says what it would do and
changes nothing. There's no `--yes`: it's local, and undone as easily.

**A prep without `[DRAFT]` is kept current like any other.** The pre-meeting refresh and transcript updates still
add their "Update HH:MM" blocks to it (nothing treats a prep without `[DRAFT]` as yours to be left alone), and they don't
put `[DRAFT]` back: the block is the news, which `ready` and `plan --json`'s `updatedAt` show (and, with `queue =
"all"`, the update's own review item, shown as `updatedSinceRead` until you `mark-read` again). The refresh looks for
messages since the prep was first written, which marking it read doesn't move (the creation time is kept). `run` never
rewrites a prep that exists; `write` by hand does. An update block going in and a marker coming out each take a short lock on
the file while they read and write it, so neither loses the other's change; `mark-read` never waits for a Claude run.

**Until 1.11.0, `plan --json`** printed the planner's rows as the Python version did (a list, local times without an
offset), for comparing the two; nothing else read it.

## Need-to-know terms, and the pause and the outbound guard

**meeting-preps reads and files: it posts nothing, sends nothing and writes nothing to the calendar, so the pause
doesn't hold it and the outbound guard has no send of its own to check.** A prep goes to your folder; anything that
leaves (a pre-read you send, a document posted by another tool) goes through that tool's own write door.

What it takes from the outbound guard ([background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s
`Outbound`) is your **need-to-know terms**, from its tiers in the settings file's folder: `outbound-guard-kit.toml` (the
kit's), any `outbound-guard-<org>.toml`, then `outbound-guard.toml` (your own `[[term]]`s: `alias`, `term`, `heard`, and
optional `patterns`). With none of these files, or no terms in them, nothing below happens and the prompts are as they
were.

- **Every prompt gets the terms.** A prep's, a leave document's and a document's prompt end their rules with a short
  block: each term, how transcripts mis-hear it (`heard`) and its alias, never its patterns, and the line "The house
  rules below say where a prep may name them (the owner's) and where never (a group prep, a pre-read)". An update's
  and a refresh's prompt have it after the house rules. **Your house rules and kinds' rules say where a prep may name
  a term**; the block only says what the terms are, so the model can recognise one however a transcript spells it.
- **`prompt` prints the block as `[need-to-know terms: code name A, code name B]`.** The prompt Claude is given has
  the words; the console never does.
- **Nothing it prints, logs, raises or notifies carries a term:** each becomes `[alias]`, in the log and its echo, the
  `plan` table, `context`, `review-stats`, error lines (a reply that wasn't a prep is quoted in one), notifications and
  review items' titles and details. A review item's file paths are kept as they are, so `mark-read` still finds it;
  `plan --json` and `ready` are for programs and print subjects and paths as they are. **The prep itself isn't
  redacted:** it's your record.
- **A series' prep naming a term is a `never-terms` check** (with `[score]` on), by alias and line:
  `need-to-know term (code name A) on line(s) 12`. A 1:1 prep may name one, as only you read it. `group_never_terms` is
  still read for this release, when the guard finds nothing.
- **Tiers that are there but don't read stop the writing:** a prep, an update or a refresh fails (logged and notified,
  as any failure), saying which file and never what's in it, until it's fixed. So does an owner's tier without the
  kit's. Nothing is written without the terms you have.

## The shared activity journal (1.12.0)

With **`journal_file`** set (top level, or in the base file so every tool shares it: by convention
`journal_file = "%EA_LOCAL%/journal.jsonl"`), each prep written, updated or refreshed, and each `mark-read`, is also
**one JSON line in a journal shared by the tools**, written through background-tools-lib's
[ActivityJournal](https://github.com/gareth-jones-zen/background-tools-lib#activityjournal), for a "while you were
away" view. Without it, nothing is written (the default).

```json
{"id":"7e21c4a09b3d","when":"2026-11-11T07:00:41.208+00:00","tool":"meeting-preps","what":"prep","by":"auto","subject":"Sam 1:1, Wed 11 Nov 11:00","rule":"prep","why":"due: to read before the meeting","item":"preps/2026-11-11-sam-jones-prep.md","sensitivity":"restricted"}
```

| `what` | When | `by` | `undo` |
|---|---|---|---|
| `prep` | a prep (or its companion, or a document) written | `auto` (the watcher, `run`); `hand` (`write`) | none |
| `update` | an update block from a transcript (`update`, `hook`, the hook's queue) | `auto` | none |
| `refresh` | the pre-meeting refresh from email and Teams | `auto` | none |
| `mark-read` | `mark-read FILE` took the draft marker out | `hand` | `meeting-preps mark-read "FILE" --undo` |
| `mark-draft` | `mark-read FILE --undo` put it back | `hand` | `meeting-preps mark-read "FILE"` |

- **Only what was written into the workspace**: never a dry run, `prompt`, `plan`, a write to a folder outside the
  workspace (`write ... --out`), or a `mark-read` that changed nothing.
- `subject` is the meeting and its start (an update's, with the transcript it came from); `item` is the prep's path in
  the workspace (the first file, for a prep with a companion). **Never a prep's contents.**
- **Every line is `"sensitivity": "restricted"`**: a prep's meeting, its file name and the transcript it was updated
  from can name a person (a 1:1 with a report) or need-to-know work, so a screen shown to others hides the whole line.
- **Writing it never fails the run**: a problem is logged (`journal: couldn't write to ...`) and the run carries on.

## Committing and review

**`[git]`** commits each file written into the repository it names, straight after writing it: only that file (or the
prep and its companion), so nothing else changed or staged in the repository is swept up. The message says what
happened, then where it came from, then your `trailers`:

```
Prep for Weekly 1-2-1 - Sam, Wed 11 Nov 10:00                  (or "Update the Weekly 1-2-1 - Sam prep from <transcripts>",
                                                                 or "Update the Weekly 1-2-1 - Sam prep from email and Teams")
Written automatically by meeting-preps (tools/meeting-preps.toml).

Co-Authored-By: Name <name@example.com>
```

A document's subject, and a prep's written with its pre-read, end ` [DRAFT]`: something there waits on you. (Until
1.13.0 every prep's did.)

With `push = true` it pushes after each commit; a push that fails is logged and the commit stays. A file written outside
the repository (`write --out`, or an `output` somewhere else) is neither committed nor queued. `commit = false` keeps the
section but commits nothing. It's [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s
`RepoCommit`: git is run from the PATH, every path is literal, another git holding the index is waited for briefly, and
the log has counts and the commit id, never contents.

**git is optional.** With `[git]` but no git installed, or a `repo` that isn't a git repository, or a folder *inside*
one rather than its top (nothing is committed into a repository the folder only sits in), the preps are written and
queued as usual, and one log line says "git: not committing: ..." (once a process: once a logon for the watcher; after
`git init`, `autostart restart` to start committing). Nothing is notified. With `push = true` and a branch with no
upstream (no remote), the commit stays and no push is tried; one log line says so.

**`originals`** keeps each file as this tool wrote it, in a folder outside the workspace, at the same relative path
(`originals/preps/2026-11-11-sam-jones-1to1-prep.md`), replaced by each later write of that file (an update, a refresh),
never by yours. **It's for a workspace without git**: to see what you changed in a draft before using it (your edits
to a weekly update are the best guide to improving its rules), compare the file with its original. With git, the
draft's commit does that, so leave it unset. It must be outside the workspace; a copy that fails is logged and never
stops a run.

**`[review]`** puts an item in a **review queue** for each draft written (background-tools-lib's `ReviewQueue`: one JSON
file that whatever starts your day reads, shows you and clears). The item's type is `prep`, `update` or `refresh`, with
`meeting`, `start`, `files` (relative to the repository, or to the workspace without `[git]`), `title` (`Weekly 1-2-1 -
Sam, 2026-11-11 10:00`) and, for an update or refresh, `from`. The same item twice is kept once.

**`queue` (1.13.0) says which writes are queued.** The queue is for things waiting on you, and a prep only waits to be
read, so:

- **`queue = "documents"`** (the default): a document's writes (a document kind's, or a leave document's: the prep,
  and each update), and a prep's **pre-read, alone**. Nothing for a prep, its update or its refresh: `ready` and
  `plan --json` show those. The pre-read's item is a `prep` with `files` naming only the pre-read, a title naming it,
  and `"clears": "start"`:

  ```json
  {"meeting": "Weekly 1-2-1 - Pat", "start": "2026-11-12T09:00", "files": ["preps/2026-11-12-pat-boss-preread.md"],
   "title": "Pre-read for Weekly 1-2-1 - Pat, 2026-11-12 09:00", "clears": "start"}
  ```

  **It clears itself once the meeting starts**: each `run` (so each of the watcher's) removes this tool's items with
  `"clears": "start"` whose `start` is at or before now, logging `review: cleared Pre-read for ...: its meeting has
  started` (`run --dry-run` says it would). By then the pre-read has gone or it hasn't, and either way it's done with.
  A document's items are left for whatever acts on them to clear.
- **`queue = "all"`**: every prep, update and refresh, the pre-read in the prep's item (`files` naming both), and
  nothing clears by itself: the behaviour before 1.13.0.

Anything else is a settings error. `queue` is this tool's own key; `file`, `source` and `lock` are the library's.

Both happen after every write that runs `after_write` (not `write --out`), before it, and neither stops a run: a failure
is logged. Either, both or neither: with neither, nothing is committed or queued.

## Hooks

**`after_write`** is given a JSON report on stdin for each file written, so another script can commit it or queue it for review:

```json
{"type": "prep", "meeting": "Weekly 1-2-1 - Sam", "start": "2026-11-11T10:00", "files": ["preps/2026-11-11-sam-jones-1to1-prep.md"]}
```

`type` is `prep`, `update` or `refresh`; an update or refresh also has `from` (the transcripts, or "email and Teams"). It runs in the settings file's folder, for up to 10 minutes. With two preps written at once, it's still run for one file at a time, after that file's commit and review item (1.15.0).

**`context_commands`** add the output of your own scripts to a kind's context. Each is told which meeting it's for in `MEETING_PREPS_START` (ISO), `MEETING_PREPS_SUBJECT` and `MEETING_PREPS_WITH` (empty for a series). One that fails or exits non-zero is named in the prep's first lines, and never stops the prep.

**`hook`** reads a transcript tool's report on stdin and updates the preps those transcripts touch (and, with `[score]`
on, queues the scorecard of any recent prepped meeting whose record has now landed: 1.18.0): a JSON list of results with a `path` (or `file`), `{"written": [...]}`, or plain paths, one a line. Only `.md` and `.txt` files count.

- **`hook_include` and `hook_exclude`** (1.5.0) say which of them are transcripts: globs relative to `workspace`, where
  `*` matches across folders (`["team/*.md", "meetings/*.md"]`, and `["*/performance-reviews/*"]` to leave a review's
  transcript out of everyone's preps). By default every `.md` and `.txt` counts.
- **`hook_queue = true`** (1.5.0) puts the update on the seat's Claude job queue (background-tools-lib's
  ClaudeHeadless), **at the front**, since a prep has a meeting to beat, and starts the queue runner in the background
  (`meeting-preps-background --config <these settings> run-queue`; a second runner just exits). The hook returns in
  about 2 seconds, so whatever ran it (doc-filer's after-run, say) isn't held up while Claude reads the preps, and a
  usage limit waits in the queue like any other job.
- **The runner is started with these settings and inherits nothing (1.15.2).** From 1.5.0 to 1.15.1 it was started
  without `--config`, so it looked for the default settings file, found none, and exited 2 before any log was open.
  Every queued update waited for claude-headless's 15-minute run instead of starting in seconds (19 Nov to 8 Dec 2026:
  a median of about 7 minutes, the worst 32). It's now started with background-tools-lib's `Shell.StartDetached`,
  which gives it none of the hook's handles, so it can't hold the hook's output open. It's watched for 2 seconds, and
  the log says how it went: `hook: queue runner started (pid 4120)`, or, if it failed at once, `hook: the queue runner
  exited 2 at start: <what it said>; the update waits for claude-headless's next run (up to 15 min)`. A runner that
  can't be started at all is logged the same way. The hook still succeeds, and the update stays queued.

## Building

It's .NET 11, published as Native AOT. It needs [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)
checked out beside this repository (or set the `BackgroundToolsLib` property to a checkout elsewhere), then:

```
dotnet test -c Release
dotnet publish src/MeetingPreps.Console -c Release -r win-x64 -o out
dotnet publish src/MeetingPreps.Background -c Release -r win-x64 -o out
```

Nothing in the tests calls Graph or Claude. Their folders come from the library's shared `TestTemp` (its README, "Test
temp space"): one run folder under `%TEMP%\tool-tests\MeetingPreps.Tests\`, removed when the run ends. `Golden/scenarios.jsonl` and `Golden/hooks.json` were the retired Python's
results, byte for byte; since 1.13.0 the scenarios that prompt for or write a prep (no `[DRAFT]` in its title) and the
commit subject of a prep without a pre-read are this tool's own, so parity with the Python ends there. A tag `v*` builds
and publishes a release.
