# Brief template

Save as `plantsim-designs/<Simulation>/brief.md`. Keep it short: the user reads it to
confirm, and the design file is written from it.

```markdown
# <Site name>: demo plant brief

Status: draft | confirmed <date> | built <date> as <Simulation>

## The demo
- Audience: <roles in the room>
- Industry and process: <in the user's words>
- Problems that cost them most: <1-2, with the recent example>
- What they should say at the end: <...>
- First demo: <date, presenter>

## The plant
- Site: <name>, <location> (time zone <IANA id>)
- Areas: <area: process type: main equipment with counts and ids>
- Scale and rhythm: <batch size and cycle, rates, nameplates>
- Materials: <what moves, or none>
- Crew: <shifts, roles, about N people>

## Tables (besides the core tables)
| Table | Looks like | Key | Written when |
| --- | --- | --- | --- |
| <name> | <system and record, e.g. LIMS sample result> | <column> | <event> |

## Tags
- About <N> tags, named Area.Asset.Measurement. Key ones: <tag: unit, normal range>

## Stories
| Story | What happens | First sign (tags) | Rows | Recurs | When |
| --- | --- | --- | --- | --- | --- |
| <id>: <title> | <...> | <...> | <...> | every <a>-<b> d | <weekdays 08:00-18:00> |

## History and life
- History: <N> days; evergreen: <yes/no>
- Plant name: <Simulation> (Dataset <Simulation>, tables <prefix>_*)

## Defaults I chose
- <everything the user did not say, so they can correct it>

## Hand-off
- Connect / Atlas: <plans, domain name, library>
- Built: <time>, <tables> tables, <tags> tags, state <live>
```
