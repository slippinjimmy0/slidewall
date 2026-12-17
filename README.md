# SlideWall

Plays PowerPoint slideshows full-screen on the conference room monitors (a different one on each screen, or the same one on all), managed from a web page on any computer in the office.

![The control page: what's on each screen, and the slideshow library](docs/screenshots/control-page.png)

- **Upload** a PowerPoint from the web page. SlideWall uses PowerPoint on the display PC to turn each slide into an image (hidden slides are skipped). This takes a few seconds per deck.
- **Pick** what plays on each monitor, or put one deck on every screen. Screens get plain names (Left, Middle, Right) that you can rename; **Which screen is which?** flashes the name on each screen.
- **Seconds per slide** is set per deck and takes effect right away. Screens showing the same deck change slides at the same moment.
- **Replace with updated file** (or just dropping in a file with a matching name) replaces a deck (like this week's calendar) and keeps it on the same screens. The old slides keep playing until the new ones are ready.
- **Pause** gets the slideshows out of the way for a meeting:
  - in the room: **Ctrl+Alt+P** (press again to resume), or move the mouse and click **Pause the displays**, or use the tray icon
  - on the web page: pause for 30 min to 4 hours, until 7 AM tomorrow, or until resumed
  - a pause started in the room ends on its own after 2 hours (changeable under Settings), so nobody has to remember to turn the screens back on
- **Download a backup** (under Settings) saves all the settings, slideshows and Live info in one file. **Restore from a backup** puts it all back, for example on a replacement PC; the password on that PC stays as it is.
- **Watch it live** on each screen card opens that screen in a new browser tab. It mirrors the screen (same slide pictures, fades, scrolling message and peeks) rather than streaming screenshots, so it's smooth and light on the network.

| After an upload, it asks where to show it | Each slideshow has a **Show on…** menu |
|---|---|
| ![Asking where a new slideshow should show](docs/screenshots/upload-ask.png) | ![The Show on menu in the slideshow library](docs/screenshots/library.png) |

## Slideshows built on the web page (test versions)

Test versions (`1.1.0-beta.4` and later) can also build slideshows without PowerPoint. The control page has a menu on the left: **Screens**, **Slideshows**, **Live info**, **PowerPoint files**, **Settings**, **Help** and **Activity log**.

- **Slideshows → New slideshow** opens the editor. **+ Add slide** offers ready-made slides:
  - **Title**, **Message** (a heading and a few lines), **Quote**
  - **Big numbers**: up to 6 tiles with a note; a note starting with + or - is colored
  - **Bar chart**: up to 3 numbers per name, an optional goal line. Up to 14 names it draws upright bars; longer lists (every store) get side-to-side bars, in two columns past 16
  - **Top & bottom**: paste every store and it shows the best and worst 3, 5, 8 or 10
  - **Line chart**: up to 3 lines (this year vs the last two), weeks or months across
  - **Table**, **Picture** (filling the screen or whole, with an optional caption)
  - **Live info card**: any card (weather, radar, scores…), kept up to date on the screens. A slideshow made only of Live info cards is how one screen can show weather while another shows news.
- The numbers go in a small grid. Copying cells in Excel and pasting into the grid fills it in; a first row of column names (words above numbers) becomes the names on the chart. Numbers show the way they were typed ("+4.2%", "$1,284") unless a format is picked.
- Slides can be dragged into a different order in the strip on the left, duplicated, or skipped (kept but left off the screens). **Clear the numbers** empties the numbers but keeps the names, and **Make a copy** (on the Slideshows page) starts next week's or next month's from this one.
- Each slideshow has a look (light, dark or bold color), a color, a font set and the company logo (the one uploaded under Live info).
- Changes save on their own; the screens show them a few seconds later. SlideWall draws each slide to a picture in a hidden browser window, so the screens play them like any other slideshow, and a regular version (after switching back) still shows the last drawn pictures.

## Live info screen

Any screen can show **Live info** instead of a slideshow (pick it in the screen's dropdown). It takes turns through cards, like slides, and skips any card with nothing to show:

- clock and date, current weather with the next few hours (plus sunrise, sunset and the moon), 7-day forecast, and active weather alerts
- an animated radar loop of the last hour around your zip code
- national headlines from the sources you tick (NPR by default; also ABC, CBS, NBC, Fox, PBS, New York Times, Washington Post, Newsweek, BBC, The Hill, Axios, CNBC, Wall Street Journal and Bloomberg), and local headlines from any news sites' RSS feeds you add
- scores and upcoming games for the teams you pick (NFL, NBA, MLB, NHL, WNBA, MLS and college). While one of them is playing, the score comes around every other card.
- the markets: S&P 500, Dow and Nasdaq for the day with a small chart, and a list of stocks you pick (it starts with a few big names; add or remove them on the page)
- traffic (optional, needs a free TomTom key): live speeds on the roads around you, with up to 6 crashes, closures and slowdowns numbered on the map and listed beside it. TomTom's free plan allows 2,500 traffic checks and 200,000 map pictures a month, so it checks every 8 minutes at weekday rush hours (6–9:30 AM, 3:30–7 PM), every 30 minutes the rest of the day (45 on weekends) and every 2 hours overnight: about 1,900 checks a month. SlideWall counts its own use (shown under Traffic) and pauses the card until the 1st if it gets close to either limit. The map shows a whole metro area (or closer in), under Traffic you can zoom in and out, move the map with the arrows, color every main road by speed or only the slow ones, use a light or dark map, put the list box on the right, the left or leave it off, make it small, medium or large with up to 3, 4 or 6 items, and show or hide the color key and your location dot; a preview updates as you go. Road closures are left out unless you tick "List road closures too" (most are small streets or overnight work). Get a key at developer.tomtom.com and paste it under What's on them → Traffic; it's checked before it's saved, and the Traffic card turns on.
- a quote of the day (built-in list, your own, or both)
- "On this day": a few things that happened on today's date, from Wikipedia (grim ones are left out)
- optional, off unless turned on: countdowns to dates you add, and birthdays and work anniversaries during their week

The **Radar map** section zooms the Radar in or out and moves it with arrows, like the Traffic map. Traffic can use TomTom's street map or a **simple map** like the Radar's (Census counties, highways and town names) with the traffic colors on top; the simple one uses half the TomTom map pictures. Both plain maps can drop the city shading, and the simple Traffic map's highway signs are off unless turned on. Towns with one of your locations get their names first, placed so they don't cover a marker.

**Your locations** (under What's on them) puts the company's own stores or offices on the Radar and Traffic maps as dots or the company logo, with or without names. Type them one per line (`Name | street address`) or import a spreadsheet (.xlsx or .csv with headings like Name, Address, City, State, Zip, and optionally Latitude and Longitude). Addresses are found with the Census Bureau's free geocoder; any it can't find are listed so they can be fixed. **Download as a spreadsheet** saves the list. The list is kept only in that PC's settings.

The Radar card can be set to show only when there's rain, snow or a weather alert on its map. The Weather alerts card in the gallery shows an example warning, so you can see what one looks like before a real one comes.

The news cards show a short summary under each headline (from the news source's own feed); untick it under National news for headlines only. Under **Keep these out of the news** you can list words or phrases (whole words, so "crash" also catches "crashes" and "crashed"); any story that mentions one in its headline or summary is left off both news cards.

The same story from two sources shows only once, even when they word it differently: headlines are compared by the telling words they share (names, places and other words few of the day's stories use count the most). The Local news card also skips stories already on the National news card. Most local TV sites mix national stories into their feeds, so under **National stories on the local sites** you can show the local stories first (the default), leave the others out, or mix everything as it comes. A story counts as local when it names your state, a town or county in it (from the census list for the state in your location), or a town with one of your locations, or when the site files it under Local.

Under **Leave out these kinds of stories** you can keep the soft stories news sites mix in off both cards: shopping, deals and betting picks; how-to and advice; celebrities and entertainment; food, travel and lifestyle; opinion columns; the station's own promos and photo requests ("We want to see your holiday lights!") (all left out by default); and sports. It goes by the site's own section (the story's web address and the feed's categories) and by tell-tale headlines like "How to…" or "25% off".

Everything is set under **Live info screen** on the web page, in four tabs: **Cards** (which cards, their order and times), **What's on them** (zip code, teams, stocks, news, quotes, countdowns, birthdays; each section folds up and shows a one-line summary), **Look**, and **Message & alerts**. The look options:

- **Themes:** Light (the default), Sand, Sky, Mint, Navy, Charcoal, Midnight black, Slate teal, Ocean, Forest green, Burgundy, Plum and Espresso, each with its own highlight color. Upload the company logo and there's also a theme made from the logo's colors.
- **At night:** optionally switch to a dark theme between sunset and sunrise.
- **Background:** soft glow, plain, gradient, dots, rings or aurora.
- **Text size:** normal, large or extra large for the list cards (news, schedule, countdowns, celebrations, history, stocks, markets), which show fewer items when the text is bigger.
- **Clock:** digital or an analog clock face; 12- or 24-hour times everywhere.
- **Logo on the cards:** the company logo at the end of each card's title row, shown in one color (white or near-black) when its own colors would blend into the theme.
- **Scrolling message:** match the theme, highlight-color bar, black or white; small, normal or large; slow, normal or fast. On PowerPoint screens the slide is shrunk slightly so the message never covers part of it.
- **Font:** five sets: Standard (Windows' Segoe UI), Modern (Inter), Friendly (Nunito), Bold (Oswald for titles and big numbers) and Classic (Lora for titles and big numbers). They apply to the cards and the scrolling message. The fonts are built in under the SIL Open Font License 1.1; see `src/web/fonts/README.txt`.
- **Weather icons:** Meteocons (the default), Windows' own emoji, 3D (Microsoft Fluent Emoji) or a simple flat set (Weather Icons). The icon sets are built in; their licenses (MIT, MIT and SIL OFL 1.1) are next to them in `src/web/icons`.
- **Sky backgrounds:** the weather cards can match the sky outside: sunny, starry night, cloudy, rain, snow, storms or fog, each with a sunrise and sunset version around those times.

The cards are shown as a gallery of small live pictures. Tick a card on or off, move it earlier or later with ◀ ▶, and give any card its own time (radar for 20 seconds, say); the rest use the usual seconds per card. Every screen times itself from the PC's clock, so Live info and the PowerPoints change together whenever their times divide evenly (10 and 20, 15 and 30).

Two extras work on every screen, not just Live info ones:

- **Scrolling message:** a line of text along the bottom of the screens ("Inventory due Friday"). It can be shown on every screen or only on Live info screens, and its look, size and speed can be changed.
- **Severe weather takeover:** during a tornado, severe thunderstorm, flash flood or similar short-term warning for your zip code, every screen shows the warning until it ends (unless the screens are paused). Can be turned off.

No accounts or API keys are needed. Weather comes from the National Weather Service (api.weather.gov), radar from NOAA over a plain map of state and county lines and town names from the Census Bureau (TIGERweb), "On this day" from Wikipedia, zip codes from zippopotam.us, scores from ESPN's public scoreboard feed, and stock prices from Yahoo Finance's public chart feed (about 15 minutes delayed). The ESPN and Yahoo feeds are unofficial and could change; if one does, those cards are skipped and the rest keeps working. The cards are web pages drawn by Microsoft WebView2 (built into Windows 11) and saved as pictures, so they play exactly like slides. Data is fetched only while something uses it.

## How it stays running

| Problem | What happens |
|---|---|
| PC reboots (updates, power cut) | Windows signs in automatically and the scheduled task starts SlideWall |
| SlideWall crashes or is closed | The scheduled task checks every minute and starts it again |
| The display code freezes | A watchdog inside SlideWall notices within 90 seconds and restarts it |
| Monitor unplugged, replugged or rearranged | Detected within 10 seconds; windows are rebuilt on the right screens |
| Something pops up over the slides | Every 30 seconds the slide windows are put back on top |
| PowerPoint hangs during a conversion | Closed after 8 minutes (only if SlideWall opened it, never during a meeting) and the deck is marked as failed with a "Try again" button |
| Web page part fails | Restarts itself after 30 seconds; the screens keep playing regardless |

Pauses, assignments and slides are saved to disk, so a restart picks up where it left off, including staying paused.

## When something goes wrong

- **Activity log** on the control page shows recent events, including from before the last restart. **Download all logs** gives a zip of the last 14 days.
- **Crashes are recorded.** If SlideWall stopped without shutting down properly (a crash, power loss, someone ending it), the next start logs that, along with whatever Windows recorded at the time: the crash details from the Application log, or the reason the PC restarted from the System log.
- **Sign-in attempts** are logged with the computer's IP address. Ten wrong passwords in a row from one computer locks sign-in from it for 5 minutes.
- **Health check for monitoring tools:** `http://<pc>:<port>/health` needs no password and returns 200 with a short JSON status while the screens are running, or 503 if the screen code has stopped responding. It includes the version, monitor count, slideshows with errors and the last error.

## Setting up the conference room PC

1. **Windows account.** Use a local account that signs in automatically. Set up auto sign-in with [Sysinternals Autologon](https://learn.microsoft.com/sysinternals/downloads/autologon), which stores the password encrypted.
2. **PowerPoint.** Install Office and **open PowerPoint once as that account**. Sign in or activate it and dismiss any first-run prompts. Conversion runs PowerPoint in the background, and a prompt it can't see would make it hang.
3. **Install SlideWall.** Copy `SlideWall-x.y.z.zip` over, unzip it, then in an **administrator** PowerShell in that folder run:
   ```powershell
   Set-ExecutionPolicy -Scope Process Bypass
   .\install.ps1 -User ConfRoom
   ```
   (`-User` is the auto sign-in account. Add `-Port 8090` if 8080 is taken.)
4. **Set the password.** Browse to `http://<pc-name>:8080` from any computer. The first visit asks you to choose the password.
5. **Recommended Windows settings** for that account:
   - Settings → Accounts → Sign-in options → *If you've been away, when should Windows require you to sign in again?* → **Never**
   - Turn off the screen saver and lock screen timeout
   - Windows Update → Advanced → set **active hours** to cover the work day
   - Notifications → Do not disturb on (optional)
   - In the BIOS, set *power on after power loss* if available
6. **Static address.** Give the PC a DHCP reservation so the control page address never changes. Bookmark it for whoever manages the screens.

To **update** SlideWall, run `install.ps1` from the new version's folder. Slideshows and settings in `C:\SlideWall\data` are kept.
To **remove** it, run `C:\SlideWall\uninstall.ps1` as administrator (add `-RemoveData` to delete the slideshows too).

## Files

```
C:\SlideWall\SlideWall.exe      the program (self-contained, no .NET install needed)
C:\SlideWall\data\state.json    settings, assignments, password hash
C:\SlideWall\data\decks\<id>\   uploaded file + converted slide images (built slideshows: drawn slides, and pictures under pics\)
C:\SlideWall\data\live\         the current Live info card pictures
C:\SlideWall\data\logs\         daily logs, kept 14 days (also under "Activity log" on the web page)
C:\SlideWall\data\running.txt    present while SlideWall runs; left behind means the last run didn't end cleanly
C:\SlideWall\SlideWall.exe.previous  the version from before the last update (for "Go back")
```

## For developers

- C# / .NET 10: WPF for the screen windows, ASP.NET Core (Kestrel) for the web page, both in one process.
- `build.ps1` produces `dist\SlideWall-<version>.zip`.
- Run locally without taking over your monitors:
  `SlideWall.exe --test-windows --port 8089 --data C:\temp\swdata`
  (each monitor becomes a small tile in the top-left corner)
- Command-line options: `--port <n>` (default 8080), `--data <folder>` (default `data` next to the exe), `--test-windows`.

## Updates

SlideWall updates itself from this repository's GitHub releases. Every night around 3 AM it checks for a newer release, downloads it, test-starts it, swaps it in and restarts (a few seconds of blank screens). Slideshows and settings are kept. The control page's Settings section shows the version, has a **Check for updates now** button, and can turn automatic updates off.

After an update, a **What's new** box at the top of the control page lists the notes of every release since the version that ran before (taken from the GitHub releases, so write the release notes for the people using it). It stays until someone closes it with the X. A control page left open reloads itself when the version changes.

**Test versions.** New features are built on the `beta` branch and published as GitHub pre-releases (tags like `v1.1.0-beta.1`). Display PCs ignore them unless **Versions** in Settings is set to **Test versions**; switching back to **Regular versions** installs the newest regular version right away, even though it's older. Settings a test version adds are kept by the regular version, so switching back and forth loses nothing.

If an update causes trouble, **Go back to version X** in Settings swaps the previous version back in and restarts. The version that was undone isn't reinstalled automatically; the next newer release is.

To publish a new version: push a tag such as `v1.2.0`. The release workflow builds `SlideWall-<version>.zip` (full install package) and `SlideWall-app-<version>.zip` (what the updater downloads) and attaches them to a GitHub release.
