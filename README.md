![BLIND](assets/BLINDGithubBanner.png)

### A client-side mod bringing flashlight exposure effects for bots in SPT.

---

In Singleplayer Tarkov, bots are not affected by flashlights. To simulate this, BLIND checks your active weapon/helmet tactical lights and applies an exposure-scaled accuracy and recoil effect to bots in the visible beam. Exposure is based on beam alignment, distance, and line of sight. The effect fades with distance and is strongest the closer a bot is to the light. This is only applied by the player; bot flashlights do not apply these effects to you or other bots.

In a future update, I'll look into applying similar exposure-scaled effects for flashbangs as well.

---

### Installation

Download the latest version from the releases page. Extract the contents of the zip into your SPT folder where your `EscapeFromTarkov.exe` is located. You should end up with:

```text
<SPT folder>\BepInEx\plugins\BLIND\BLIND.dll
```

The plugin creates its configuration at:

```text
<SPT folder>\BepInEx\config\wozzy.blind.cfg
```

---

### Configuration

| Setting | Default | Description |
| --- | ---: | --- |
| `General.Enabled` | `true` | Enable or disable all effects. |
| `Exposure.MaximumRangeMeters` | `35` | Maximum range capped at 75, additionally capped by the active Unity light's range. |
| `Effects.MaximumAimErrorDegrees` | `4` | Maximum exposure-scaled angular deviation applied to each bot shot at full exposure. Capped to 0–100 degrees. |
| `Effects.ExtraRecoilDegreesPerShot` | `0.5` | Additional gameplay-only shot deviation accumulated after each exposed shot and recovered over time while exposed. Capped to 0–100 degrees per shot; accumulated recoil is capped at 100 degrees. |
| `Diagnostics.ShowOverlay` | `false` | Show the optional in-game diagnostics overlay. |

When enabled, the overlay reports whether a raid world was detected, how many weapon/helmet light controllers and active spot lights BLIND found, bot exposure samples, and counters for bot shots intercepted, shots detected in the beam, ballistic direction hooks, shot accuracy deviations, and silent recoil contributions applied. Ballistic direction hooks count bot shot directions intercepted at ballistics shot creation, separately from the accuracy deviation count.

---

### Performance and compatibility

Light state refresh is internal and fixed at 0.5 seconds. Bot exposure checks are processed one player per frame instead of scanning all bots in one periodic batch. BLIND uses a reusable non-allocating raycast buffer for obstruction checks and does not check bots outside the current beam cone.

Shot deviation is applied to the direction supplied to ballistics shot creation only while a bot's gunshot is being constructed, without changing the bot's look direction or visible recoil offset. The active raid world is captured from the game-start callback; BLIND does not poll the scene with repeated global object searches in menus. Enabled spot lights determine exposure; Unity light intensity values are not used to suppress the effect.

The aim and recoil hooks use game internals. Changes to the game or other mods that replace bot aiming behavior may affect compatibility.
