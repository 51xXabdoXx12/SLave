# Changelog

## v1.1 — Slave System Plus: New Units, Rank Dialogues & Stability Update

### New slave units (57 total)
- **Men** (`SlavesVan.xml`): one slave troop per culture, keeping their natural
  vanilla upgrade chains — you recruit a slave and upgrade him through the
  regular tree.
- **Women** (`SlavesWomen.xml`): 6 cultures × 3 tiers, fully self-contained tree
  per culture: *Slave Woman* → *Freedwoman* → *Woman-at-Arms*.
- **Children** (`SlavesChildren.xml`): 6 cultures × 3 tiers, self-contained tree:
  *Slave Child* → *Slave Youth* → *Fledgling*.
- **Cultureless fallback trio** (`SlavesFallback.xml`): for any culture without
  dedicated units — *Slave* / *Slave Woman* / *Slave Child* → *Skilled …* →
  *Veteran …* (3 tiers each, English names, no culture words).
- **Nord pack** (`slaveenord/Slavenord.xml`): extra women and children tiers for
  the Nord faction.
- All units are ordinary troops (not heroes) with proper stats, equipment and
  upgrade targets (41 upgrade chains total).

### Slave market
- The slave trader now offers **all three categories** — men, women and children
  (previously men only).
- Restocks every 7 days (configurable), 2–10 units per category, priced from the
  unit's real combat value.

### Rank-based lord dialogues
- Lords now react to slave recruitment **by their actual rank** — Ruler, Royal
  Family, Clan Leader or Regular Lord — never by clan tier or wealth.
- Persuasion success rate scales with rank (×0.70 → ×1.00) and lord personality.
- Relation penalties and recruitment rewards (renown/influence) scale with rank:
  kings give the biggest rewards but are hardest to persuade.

### Appearance (official vanilla IDs)
- **Women**: `BodyProperty.townswoman_{culture}` (confirmed for all 6 cultures),
  vanilla-style `hair_tags` (culture name) with a `Cleanface` tattoo.
- **Children**: explicit `BodyProperties` / `BodyPropertiesMax` with dynamic age
  **8.5–12** (proper child-sized bodies) and real 128-hex face keys taken from
  actual child characters, plus culture hair/beard tags and `Cleanface` tattoo.
  No template lookup at all — zero native crash risk.
- **Fallback trio**: `Culture.neutral_culture` + empire pools — the same pattern
  vanilla uses for neutral-culture troops (e.g. `company_of_trouble_character`),
  proven safe in party screens.

### Fixes
- **Party screen crash (native)**: removed unconfirmed child body pools that
  crashed the game's face/mesh renderer when opening party screens. Every face
  template now uses only pools and patterns proven in vanilla game data.
- **Adult-sized children**: troops ignore the NPC `age` attribute — body age
  comes from the rolled `BodyProperties` (that is why broken templates render as
  babies: age 0). Children now roll explicit young ages instead of adult pools.
- **Cheat troop list**: `ssp_slave_*` troops are hidden from the cheat spawn list
  (patch on `TaleWorlds.CampaignSystem.Party.PartyScreenManager.
  GetRosterWithAllGameTroops`). The filter now **installs itself via
  `Harmony.PatchAll`**, so it keeps working even if the build project compiles a
  stale `SubModule.cs`. Failure-safe: any error is logged and never breaks the
  party screen.

### Diagnostics
- **Build stamp** (`2026-12-18a`) logged from three source files — the debug log
  now proves exactly which sources were compiled.
- **Early boot log buffer**: boot messages (filter install status, patch steps)
  are buffered until MCM diagnostic logging is enabled, then flushed with an
  `[early]` prefix into `Modules/SlaveSystemPlus/SlaveSystemPlus_Debug.log`.

### In-game test checklist
- [ ] Cheat troop list shows no `ssp_slave_*` entries.
- [ ] Opening a party screen (own party, transfer, cheat spawn) does not crash.
- [ ] Women show proper faces and culture hair (not default bodies).
- [ ] Child units render small/young.
- [ ] Slave trader offers men, women and children.
- [ ] `SlaveSystemPlus_Debug.log` contains the build stamp and
      `Cheat troop filter ... installed on ...` on game start.
