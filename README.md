# Claude Quota for Windows

Shows how much of your Claude 5-hour and weekly quotas you have left, next to the clock on Windows 10 and 11. Works with Claude Code.

This is an unofficial personal project. It is not made or endorsed by Anthropic.

<img src="preview.png" width="400" alt="The panel open above the taskbar: 62% of the 5-hour quota and 36% of the weekly quota left">

The numbers in all pictures here are made up, and the desktop around them is drawn.

## Uses none of your quota, and leaves your sign-in alone

**The checks use zero quota.** Each one runs `claude -p /usage`, which looks up your usage and sends nothing to a model. In testing, Claude Code reported 0 turns and a cost of $0 for it, and no model requests were made.

**The app never sees your password or sign-in token.**

- You sign in through Claude Code and Anthropic's own page in your browser. The app only opens that window for you.
- Claude Code keeps the sign-in, as it does without this app. The app has no code that opens, copies or sends it.
- The app makes no network connections. Claude Code does, to look up your usage.
- The app reads one Claude Code file, `.claude.json`, and uses only the usage entry in it.

You can check all of this yourself: the whole app is one readable file, `ClaudeQuota.cs`, and it is built on your own PC.

## What you need

- Windows 10 or 11.
- Claude Code for Windows, version 2.1.216 or newer, signed in with your Claude plan (Pro, Max, Ultra, Team or Enterprise). Claude Code inside WSL does not count.

If you do not have Claude Code yet, open PowerShell and run:

```powershell
irm https://claude.ai/install.ps1 | iex
```

## Install

1. On GitHub, click **Code**, then **Download ZIP**. Right-click the zip file and choose **Extract All**.
2. In the new folder, double-click **install.cmd**.

If Windows shows a "Windows protected your PC" box, choose **More info**, then **Run anyway**. It appears for scripts that came from the internet.

The installer builds the app on your PC with the C# compiler that is part of Windows. It needs no administrator rights and downloads nothing. The app starts with Windows from then on.

The panel opens by itself the first time. If Claude Code is missing or signed out, the panel says so and has a link that fixes it.

## Reading it

<img src="icons.png" width="560" alt="The icons: 5-hour, weekly, low, out of date, needs attention, and both numbers in one icon">

| You see | It means |
|---|---|
| Orange bar | 5-hour quota |
| Blue bar | Weekly quota |
| The number | Percent you have left |
| Red bar | 15% or less left |
| Gray number | The numbers are more than 20 minutes old |
| ! | Something needs you. Click it. |
| - | Waiting for the first numbers, or this account has no quotas |

Click a number to see when each quota resets. If your plan has weekly limits for single models, they are listed there too.

Right-click a number for options: show percent used, combine both numbers in one icon, turn the 5-minute checks or the alerts off, or stop starting with Windows.

<img src="menu.png" width="400" alt="The right-click menu with its options">

*Illustration. Windows draws the menu in its own style.*

**No numbers next to the clock?** Click the ^ arrow and drag them out. On Windows 11 the app asks Windows once to show them, but that does not always work.

## Alerts

<img src="alert.png" width="400" alt="A notification: Claude quota is low, 5-hour, 14% left">

*Illustration. Windows draws the notification in its own style.*

Windows shows a notification when a quota has 15% left, and again at 5%. Each level alerts once per window, also if you restart your PC. Click the notification to open the panel. The app checks every 5 minutes, so heavy use can pass a level before the alert appears. Do Not Disturb in Windows can hide alerts.

## Turning the periodic checks off

Right-click a number and untick **Check every 5 minutes**. The app then checks only when it starts, when you open the panel, and when you choose **Refresh**. The numbers turn gray after 20 minutes, and low-quota alerts can only appear after one of those checks.

### What that saves

These are estimates, worked out from the test measurements under [What it uses](#what-it-uses). A check runs every 5 minutes, but not while the PC is locked or asleep.

| | 8 hours of use (96 checks) | On all day (288 checks) |
|---|---|---|
| Memory spikes avoided, about 125 MB each | 96 | 288 |
| Network traffic avoided | about 3.5 MB | about 10 MB |
| Processor time avoided | 10 to 20 seconds | 30 to 60 seconds |

**Memory between checks does not change.** The app stays open, so it keeps using about 100 MB. To free that too, right-click a number and choose **Quit**. Each spike lasts only as long as the check, usually a second or two at most.

Other advantages:

- Claude Code is not started in the background every 5 minutes, so there is less for security software to scan and log.
- Claude Code does not rewrite its `.claude.json` file for each of those checks.
- Anthropic limits how often usage can be checked. Fewer checks make it less likely that you reach that limit.

The checks you start yourself, by opening the panel or refreshing, still use the same amount each. On most PCs the saving is too small to notice, and the cost is that low-quota alerts mostly stop. Leave the checks on if you rely on the alerts.

## What it uses

Measured in a test environment, not on a real Windows PC:

- Between checks: almost no processor time. Memory was about 100 MB there, and is probably lower on Windows.
- Each check: Claude Code runs for a moment, using about 125 MB of memory and 0.1 to 0.2 seconds of processor time.
- Network: about 36 KB per check, or roughly 10 MB if the PC is on all day.
- Quota: none.

## How it works

- Every 5 minutes the app runs `claude -p /usage`. This is Claude Code's own usage command.
- Claude Code saves each reading in `.claude.json` in your user folder. The app takes that one entry from the file and ignores the rest.
- If a refresh fails, the app keeps the last numbers and shows how old they are.

The place where Claude Code saves its readings is not documented, so an update to Claude Code could break this app.

## Changing it

The settings are at the top of `ClaudeQuota.cs`: how often it refreshes, when the bar turns red, and when alerts appear. Run `install.cmd` again after a change. Your options are kept.

## If something is wrong

| Problem | What to do |
|---|---|
| "Claude Code isn't signed in" | Click **Sign in**, or run `claude auth login`. Being signed in to the Claude desktop app may not be enough. |
| "Too old to report your quotas" | Click **Update Claude Code**, or run `claude update`. |
| "Couldn't refresh" | Usually the network, or Anthropic limiting how often usage can be checked. The app tries again by itself. |
| Security software reacts to install.cmd | It compiles a program, which some security tools flag. `ClaudeQuota.cs` is the complete source. |
| Smart App Control blocks the app | Windows 11 can block programs that are not signed, and this one is not. |
| It stopped working | Look for `error.txt` in `%LOCALAPPDATA%\Programs\ClaudeQuota`. |

## Uninstall

Open Windows **Settings > Apps > Installed apps**, find Claude Quota and choose **Uninstall**. On Windows 10 it is under **Settings > Apps > Apps & features**. Running `uninstall.cmd` does the same.

## Credit

The idea comes from [claude-usage-menubar](https://github.com/cameronha/claude-usage-menubar) by Cam Houser, which does this on a Mac for the 5-hour quota. The Windows version is new code.

## License

[MIT](LICENSE)
