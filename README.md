# Retainer Maid


Retainer Maid tidies up your inventory, takes out the trash, and scolds you nicely when you hold on to one more "just in case" item.

The plugin will read your bags, your retainers, your saddlebags (reg and premium), armoury chest, armoire, and your glamour dresser. And lay them out so you can either manually reorganize things around or just one-click things into order.



## What the maid can do

- **Planner** - see your items as a grid. Move stacks by hand, or ask the maid to build a better layout. Items are groupd by ingame category and "general" broader categories.
  - **Organizer Mode**: Default, just... organises stuff.
  - **Retainer Reduction Mode:** if you plan to halt paying your sub on a handful of retainers / is permanently getting rid of them / is quitting the premium mobile app only. Plenty of options there.

- **Assignments** - for better control of what goes where, tell each retainer what it is for. Set preferred and secondary categories, pick storage groups, and see which items match each rule. Use this to nudge certain items to certain places.
  
- **Advisor** - quick advice panel. Tries to point items that belong in the
  Armoire, Glamour Dresser, for sale, etc.

- **Execution** - preparation and step-by-step to reflect the changes in your actual inventory
  - **Dry run**: just a simulation to maybe catch unforseen space deadlocks.
  - **Guided**: sequential steps to follow. It highlights your inventories for easier search.
  - **Auto**: let the plugin move items for you. It is off by default. If using the automation fork, can be enabled in settings. Unavailable on the clean version.
- **Selling**: marks stuff for sale.
  - **NPC Sale** - shows mostly junk that can be sold for pennies.
  - **Deal Appraisal** - find deals that are somewhat good. Market deals show     net profit and amount of sales (reported by Universalis). NPC deals show vendor value. Staples, useful items, protected items, and rare collection items are left alone.


## Before you begin

Retainer Maid handles many items at once. Keep these points in mind:

- Protected, equipped, gearset, and off-limits items are always skipped.
- NPC sales and market sales may be tossed into a Market Staging retainer or in your main Inventory.
- Automated mode is experimental.
- The maid is not a genie. Check the plan before you run it.


## Installation

### From the custom repository

```
  https://raw.githubusercontent.com/andromika/retainer-maid/main/repo.json
```

 - Type `/rmaid` in-game and say hello.



## Commands

| Command | What it does | 
| --- | --- | 
| `/rmaid` | Open or close the maid's window. |
| `/rmaid plan` | Open the Planner. |
| `/rmaid advisor` | Open the Advisor. |
| `/rmaid sell` | Open the Selling window. |
| `/rmaid settings` | Open Settings. |


## Build from source

You need the .NET 10 SDK and the Dalamud SDK packages (NuGet restores them).

```sh
git clone https://github.com/andromika/retainer-maid.git
cd retainer-maid
dotnet build RetainerMaid.sln
```

The plugin output lands in `RetainerMaid.Plugin/bin/Debug/`. Add that folder
as a Dev Plugin Location in Dalamud.

Run the tests:

```sh
dotnet test
```

Build without the automation code:

```sh
dotnet build RetainerMaid.Plugin/RetainerMaid.Plugin.csproj -p:EnableAutomation=false
```

This build has no automated movement or vendor actions. Everything else
still works.

## Project layout

| Folder | Contents |
| --- | --- |
| `RetainerMaid.Core` | Rules, planning, safety checks, appraisal, and storage. |
| `RetainerMaid.Automation` | Automated execution logic. No game calls. |
| `RetainerMaid.Plugin` | Dalamud plugin, UI, adapters, and assets. |
| `tests` | Unit tests for Core and Automation. |

## Version

Retainer Maid targets Dalamud API 15 (FFXIV patch 7.5, .NET 10).

---

#### A small request from the maid

Please report bugs. Please also tell her she did a good job once in a while.
She works hard... ish

