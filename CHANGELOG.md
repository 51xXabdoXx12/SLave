# Changelog

## v1.1 — Slave System Plus content update (2026-12-17)

Delivered across PRs #1–#6 (all merged into `main`).

### New content
- **57 new slave units** (NPCCharacters, ordinary troops — not heroes):
  - `SlavesVan.xml` — men per culture, keeping their natural vanilla upgrade chains.
  - `SlavesWomen.xml` — 6 cultures x 3 tiers, self-contained tree per culture
    ("Slave Woman" -> "Freedwoman" -> "Woman-at-Arms").
  - `SlavesChildren.xml` — 6 cultures x 3 tiers, self-contained tree
    ("Slave Child" -> "Slave Youth" -> "Fledgling").
  - `SlavesFallback.xml` — cultureless fallback trio (men/women/children,
    3 tiers each): "Slave" / "Slave Woman" / "Slave Child" -> "Skilled ..." -> "Veteran ...".
  - `slaveenord/Slavenord.xml` — Nord extras (3 women + 3 children tiers).
- **Rank-based lord dialogues**: rank from the lord's actual position
  (Ruler / Royal Family / Clan Leader / Regular Lord) — never clan tier.
  Persuasion chance and relation penalties scale with rank; recruitment
  rewards (renown/influence) scale with rank.
- **Slave market**: women and children now appear in the slave trader
  alongside men (restock every 7 days, 2-10 per category).

### Fixes
- **Cheat troop list**: `ssp_slave_*` troops are hidden from the cheat
  spawn list (patch on `TaleWorlds.CampaignSystem.Party.PartyScreenManager.
  GetRosterWithAllGameTroops`, installed at SubModule load, failure-safe).
- **Party screen crash**: removed unconfirmed child body pools that crashed
  native face/mesh rendering; all face templates now use only pools proven
  in vanilla game data.
- **Appearance (official vanilla IDs)**:
  - Women: `BodyProperty.townswoman_{culture}` (confirmed for all 6 cultures)
    + vanilla-style `hair_tags` (culture name) with a `Cleanface` tattoo.
  - Children: `BodyProperty.townsman_{culture}` + `age="10"` (the game has
    no child body pools — even child templates use adult pools).
  - Fallback trio: `Culture.neutral_culture` + empire pools (same as vanilla
    `company_of_trouble_character` — proven safe in party screens).
- **Early boot logging**: SlaveModLog buffers boot messages until MCM
  logging is enabled, then flushes them with an `[early]` prefix — filter
  install status is now visible in `SlaveSystemPlus_Debug.log`.

### In-game test checklist
- [ ] Cheat troop list shows no `ssp_slave_*` entries.
- [ ] Opening a party screen (own party, transfer, cheat spawn) does not crash.
- [ ] Women units show proper faces and culture hair (not default bodies).
- [ ] Child units render young/small.
- [ ] Slave trader offers men, women and children.
- [ ] `SlaveSystemPlus_Debug.log` contains
      `[early] Cheat troop filter installed on ...` on game start.
