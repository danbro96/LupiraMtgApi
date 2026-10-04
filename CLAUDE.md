# LupiraMtgApi — repo rules

Docs: `docs/architecture.md`.

## Layout
- Four bounded-context libraries (Pricing, Catalog, Recognition, Collections) plus a thin host. No ASP.NET reference in any library; keep it that way.
- Dependencies: `Catalog -> Pricing`, `Recognition -> Catalog`, `Collections -> Catalog`, host -> all. A new cross-context dependency that closes a cycle belongs in the host.
- Not event-sourced: Marten documents only.

## Placement decisions
- Object storage (`IImageStore`, S3, config section `S3`) lives in Catalog; Recognition gets it transitively.
- `LupiraMtgDbContext` (`cards`, `auth` schemas) is owned by Catalog; Recognition, Collections and the host inject it directly (one migration chain). Pricing is a leaf with its own `PricingDbContext` (`prices` schema, own chain).
- Scryfall sync (`ScryfallSyncRunner`/`ScryfallSyncJob`, `Workers/`) lives in the host: it writes Catalog data, feeds Pricing and rebuilds Recognition indexes, so in Catalog it would cycle.
- No OpResult/Caller seam. Services return plain DTOs, nullable or `bool`; Collections uses a local `Op<T>` only where a method has more than one outcome. Host handlers map to `TypedResults`.

## Schema
- Dev auto-migrates EF and lets Marten create/update. Outside Development Marten is `AutoCreate.None` and nothing migrates on boot.
- Prod schema: `dotnet run --project src/LupiraMtgApi -- --apply-schema` (one-shot, exits).
- EF tooling: `dotnet ef ... --project src/LupiraMtgApi.Catalog --startup-project src/LupiraMtgApi` (Pricing: `--project src/LupiraMtgApi.Pricing`).
- `card_printings.TypeLineFull` is a generated column; never write it.
