# dsf-python refuses null values that DSF 3.7.1 reports

Draft of a report to Duet3D (repository `Duet3D/dsf-python`), finding SU10 of `design/open-findings.md`. Not sent yet.

---

**DSF 3.7.1 reports null for four object model values that dsf-python 3.7.0.post1 refuses, so `get_object_model()` raises TypeError**

DSF 3.7.1 (commit 35d31a58f, "Bug fixes for the object model, feed holds and M997") made these values nullable "as reported by RRF":
- `state.powerFailScript` (`src/DuetAPI/ObjectModel/State/State.cs`), null when no power fail script is configured (no M911);
- `job.file.fileName` (`src/DuetAPI/ObjectModel/Job/GCodeFileInfo.cs`);
- the items of `ledStrips` (`src/DuetAPI/ObjectModel/ObjectModel.cs`);
- the items of `move.keepout[].coords` (`src/DuetAPI/ObjectModel/Move/KeepoutZone.cs`).

The same commit lets `spindles[].min`, `max`, `maxPwm` and `boards[].directDisplay.encoder` default to null.

dsf-python 3.7.0.post1 (the latest release on PyPI, branch `v3.7-dev` at 9fbeb1460) still declares the first four as non-nullable. `ObjectModel.from_json` and `update_from_json` raise a TypeError for them:

| Value reported as null | dsf-python 3.7.0.post1 | dsf-python 3.7.0b1 |
|---|---|---|
| `state.powerFailScript` | refused: `State._power_fail_script must be of type <class 'str'> or a compatible JSON element to update from. Got NoneType: None` | refused |
| `job.file.fileName` | refused: `GCodeFileInfo._file_name must be of type <class 'str'> ...` | accepted |
| an item of `ledStrips` | refused: `None is not allowed for collection of type <class 'dsf.object_model.led_strips.led_strip.LedStrip'>` | refused |
| an item of `move.keepout[].coords` | refused: `None is not allowed for collection of type <class 'dsf.object_model.move.keepout_zone.KeepoutZoneCoordinates'>` | refused |
| `spindles[].min`, `max`, `maxPwm` | accepted | accepted |
| `boards[].directDisplay.encoder` | accepted | accepted |

Effect: on DSF 3.7.1, a Python plugin that reads the whole model, e.g. with `SubscribeConnection.get_object_model()`, fails as soon as one of these values is null. On a machine without M911, `state.powerFailScript` is null from the start, so the plugin cannot start. Seen with two SBC plugins on DSF 3.7.1 and dsf-python 3.7.0b1: both ended at their first `get_object_model()` with the TypeError of `power_fail_script` and were restarted by the plugin service in a loop. With DSF 3.7.1-rc.1 on the same machine and firmware they ran.

Sample (no hardware needed): `sample.py` next to this file.

```
python3 -m venv venv && venv/bin/pip install dsf-python==3.7.0.post1 && venv/bin/python sample.py
```

Suggested fix: make the four values optional in dsf-python, as in DuetAPI (`str | None` for `power_fail_script` and `file_name`; collections that allow None items for `led_strips` and `KeepoutZone.coords`), and release it together with DSF 3.7.1.
