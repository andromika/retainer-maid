# Retainer Maid


Retainer Maid tidies up your inventory, takes out the trash, and scolds you nicely when you hold on to one more "just in case" item.

The plugin will read your bags, your retainers, your saddlebags (reg and premium), armoury chest, armoire, and your glamour dresser. And lay them out so you can either manually reorganize things around or just one-click things into order. 

<img width="1287" height="678" alt="image" src="https://github.com/user-attachments/assets/a91ae677-75d5-49dd-8fd7-74c1a0b3a29c" />
<sub><em>You also get a small Kafra at the sidebar, you can hide her if so you wish.</em></sub>



## What the maid can do

- **Planner** - see your items as a grid. Move stacks by hand, or ask the maid to build a better layout. Items are groupd by ingame category and "general" broader categories.
  - **Organizer Mode**: Default, just... organises stuff.
  - **Retainer Reduction Mode:** if you plan to halt paying your sub on a handful of retainers / is permanently getting rid of them / is quitting the premium mobile app only. Plenty of options there.

- **Assignments** - for better control of what goes where, tell each retainer what it is for. Set preferred and secondary categories, pick storage groups, and see which items match each rule. Use this to nudge certain items to certain places.
  
- **Advisor** - quick advice panel. Tries to point items that belong in the
  Armoire, Glamour Dresser, for sale, etc.
<img width="500"   alt="image" src="https://github.com/user-attachments/assets/9f4324ec-1b40-4ae5-817f-b33f200636fe" />


- **Execution** - preparation and step-by-step to reflect the changes in your actual inventory
  - **Dry run**: just a simulation to maybe catch unforseen space deadlocks.
  - **Guided**: sequential steps to follow. It highlights your inventories for easier search.
  - **Auto**: let the plugin move items for you. It is off by default. If using the automation fork, can be enabled in settings. Unavailable on the clean version.
<img width="522" height="456" alt="image" src="https://github.com/user-attachments/assets/1da5b243-5b27-4d6f-9679-18da7717ca86" />


- **Selling**: marks stuff for sale.
  - **NPC Sale** - shows mostly junk that can be sold for pennies.
  - **Deal Appraisal** - find deals that are somewhat good. Market deals show     net profit and amount of sales (reported by Universalis). NPC deals show vendor value. Staples, useful items, protected items, and rare collection items are left alone.
<img width="1143" height="694" alt="image" src="https://github.com/user-attachments/assets/813c4315-d06d-450e-adb5-99a520228564" />

---

## Themes
The light and dark themes are based off of **[Rosé Pine](https://rosepinetheme.com/)** color scheme ([GitHub](https://github.com/rose-pine)). With a slight tinge of brown as a small reference to Ragnarok Online's Kafras.
<p>
  

<img width="500" height="340" alt="image" src="https://github.com/user-attachments/assets/af35f05b-71ce-4a0e-86b2-3e5908e8e40d" />
<img width="500" height="340" alt="image" src="https://github.com/user-attachments/assets/36694d70-e4de-46e1-ab82-3850876aaba1" />



</p>


<p align="center">
  <img  width="500"   alt="image" src="https://github.com/user-attachments/assets/902f880f-aaab-442b-9001-9d13d8338f53" /><br>
  <sub>
<i>(The default Dalamud UI Theme is also an option)</i>
</sub>
</p>



## Before you begin

Retainer Maid handles many items at once. Keep these points in mind:

- Protected, equipped, gearset, and off-limits items are always skipped.
- NPC sales and market sales may be tossed into a Market Staging retainer or in your main Inventory.
- Automated mode is experimental.
- The maid is not a genie. Check the plan before you run it.


<img width="400"   alt="image" src="https://github.com/user-attachments/assets/a88b5b81-53e9-486f-8d8b-6a995180c0ea" />


## Installation

### From the custom repository

```
  https://raw.githubusercontent.com/andromika/dalamud-plugins/refs/heads/main/plugins-public.json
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

