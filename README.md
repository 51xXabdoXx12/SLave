# SLave — Slave System Plus

Mod source for Mount & Blade II: Bannerlord.

## Slave troops (XML)

| File | Content |
|---|---|
| `SlavesVan.xml` | Male slaves per vanilla culture (`ssp_slave_{culture}`), upgrade naturally into the culture's basic recruit |
| `SlavesWomen.xml` | Women slave trees per culture: Slave Woman → Freedwoman → Woman-at-Arms |
| `SlavesChildren.xml` | Children slave trees per culture: Slave Child → Slave Youth → Fledgling |
| `SlavesFallback.xml` | Cultureless fallback slaves (men/women/children, 3 tiers: Slave → Skilled Slave → Veteran Slave). Used **only** when the mod does not know a culture (e.g. kingdoms added by other mods) |
| `slaveenord/Slavenord.xml` | Nord men/women/children (written to ModuleData only when NavalDLC is enabled) |

`XmlLoader.ApplySlaveTroopXmls()` copies the four root-level XML files into
`ModuleData` on every startup.

### Build requirement (csproj)

The four root-level troop XMLs must be embedded resources:

```xml
<ItemGroup>
  <EmbeddedResource Include="SlavesVan.xml" LogicalName="SlaveSystemPlus.SlavesVan.xml" />
  <EmbeddedResource Include="SlavesWomen.xml" LogicalName="SlaveSystemPlus.SlavesWomen.xml" />
  <EmbeddedResource Include="SlavesChildren.xml" LogicalName="SlaveSystemPlus.SlavesChildren.xml" />
  <EmbeddedResource Include="SlavesFallback.xml" LogicalName="SlaveSystemPlus.SlavesFallback.xml" />
</ItemGroup>
```

## Lord rank system

Dialogue and persuasion adapt to the lord's actual standing in the kingdom —
not to clan strength:

- **Ruler** (kingdom leader) — hardest persuasion (×0.70), Hard difficulty,
  −60 relation penalty with his kingdom, +50 renown / +100 influence reward
- **Royal Family** (member of the ruling clan: heir, king's son…) — ×0.80,
  −40 relation, +30 renown / +60 influence
- **Clan Leader** — ×0.90, −30 relation, +20 renown / +40 influence
- **Regular Lord** — ×1.00, −20 relation, +10 renown / +20 influence

Clan Tier only nudges persuasion slightly (−1% per tier) — it never changes
the rank itself.
