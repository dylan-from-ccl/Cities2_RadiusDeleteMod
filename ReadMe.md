# Radius Delete: Bulk Bulldoze

> **AI-GENERATED SOFTWARE DISCLAIMER:** This fork and its Cities: Skylines II 1.6 compatibility changes were generated with AI assistance. Review the source, back up important saves, and test in an isolated playset before using it on a city you care about.

A radius bulldoze tool with object type filters.

## Features:
- Adjustable radius size
- Filters for object types (roads, buildings, trees, props, surfaces)
- Compatible with both the vanilla bulldozer and Better Bulldozer.

## How to Use:
Open the bulldoze tool and there will be a new radius option.

Also check out my other mods, Better Transit View and Traffic Spy :)

## Compatibility

Version 1.3.1 targets Cities: Skylines II 1.6 and must be rebuilt with the current official modding toolkit for later game versions.

For simulation safety, 1.3.1 leaves fixed network chains and compound entities with upgrades, attachments, subnets, or subareas untouched. These structures require a complete multi-entity bulldoze graph and must not be partially removed by a radius operation. Ordinary buildings with game-managed subobjects remain supported.

## Validation checklist

Before publishing an update, test with an isolated playset and inspect `Player.log` after each group:

- Each object filter alone and in mixed combinations.
- Roads, intersections, bridges, adjacent segments, and nodes near the radius boundary.
- Buildings with upgrades or extensions, plus user-created and overridden surfaces.
- Repeated clicks, held dragging, maximum radius, and dense selections over 500 entities.
- Switching tools, saving, reloading, and using both vanilla bulldoze and Better Bulldozer.
