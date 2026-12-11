"""dsf-python and the object model of DSF 3.7.1: values that DSF 3.7.1 reports as null (Duet3D DSF 35d31a58f)

Run: python3 -m venv venv && venv/bin/pip install dsf-python==3.7.0.post1 && venv/bin/python sample.py
"""
from importlib.metadata import version

from dsf.object_model import ObjectModel

CASES = {
    "state.powerFailScript": {"state": {"powerFailScript": None}},
    "job.file.fileName": {"job": {"file": {"fileName": None}}},
    "ledStrips item": {"ledStrips": [None]},
    "move.keepout[].coords item": {"move": {"keepout": [{"coords": [None]}]}},
    "spindles[].min/max/maxPwm": {"spindles": [{"min": None, "max": None, "maxPwm": None}]},
    "boards[].directDisplay.encoder": {"boards": [{"directDisplay": {"encoder": None}}]},
}

print("dsf-python", version("dsf-python"))
for name, data in CASES.items():
    try:
        ObjectModel.from_json(data)
        print(f"accepted  {name} = null")
    except TypeError as e:
        print(f"refused   {name} = null: {e}")
