# In-game addon documentation

The [Artisan Logbook addon](../../README.md) records crafting activity in World of Warcraft. A small always-loaded Loader starts Core when a profession or the logbook is opened; Core captures and stores observations; UI provides the in-game browser; Tracer is optional and intended for diagnostics.

## Getting started

- [Deployment and supported clients](deployment.md) — installation, local builds, Retail and Forever, release procedures.
- [In-game interface](ui.md) — views, navigation, interaction and visual acceptance.

## Technical reference

- [Craft capture and Tracer](capture.md) — event recording, diagnostic traces and evidence boundaries.
- [Crafting observations](crafting-observations.md) — operation correlation and provenance.
- [Ledger and retention](storage.md) — SavedVariables schema, durable facts and aggregates.
- [Resourcefulness measurements](resourcefulness.md) — coverage, normalization and statistical integrity.
- [Public Lua API](lua-api.md) — projections and callbacks.
- [Diagnostics inspector](diagnostics.md) — `/al_debug` and troubleshooting.
- [Lazy loading](lazy-loading.md) — Loader, activation, degraded fallback, live evidence and manual acceptance.
- [Lazy-loading acceptance](lazy-loading-acceptance.md) — step-by-step production live acceptance and eager-versus-lazy measurement protocol.

For build and test commands, see [CONTRIBUTING](../../CONTRIBUTING.md).
