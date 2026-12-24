"""Read Seedbean and editor outputs independently of Potato and Unity, one JSON value at a time."""
import json
import re
import sys
from contextlib import ExitStack
from pathlib import Path
from struct import Struct

SPACE = re.compile(r"\s*")


class Reader:
    def __init__(self, file):
        self.file = file
        self.decoder = json.JSONDecoder()
        self.buf = ""
        self.i = 0

    def peek(self):
        while True:
            if self.i + 2048 >= len(self.buf):
                self.buf = self.buf[self.i:] + self.file.read(1 << 20)
                self.i = 0
            if self.i < len(self.buf) and self.buf[self.i].isspace():
                self.i = SPACE.match(self.buf, self.i).end()
            if self.i < len(self.buf) or not self.buf:
                return self.buf[self.i:self.i+1]

    def take(self, token):
        assert self.peek() == token, (self.file.name, token, self.buf[self.i:self.i+50])
        self.i += 1

    def value(self):
        self.peek()
        try:
            result, self.i = self.decoder.raw_decode(self.buf, self.i)
        except json.JSONDecodeError:
            self.buf = self.buf[self.i:] + self.file.read(1 << 20)
            result, self.i = self.decoder.raw_decode(self.buf)
        return result

    def section(self, key):
        self.take("{" if key == "angleData" else ",")
        assert self.value() == key
        self.take(":")

    def items(self):
        self.take("[")
        if self.peek() != "]":
            while True:
                yield self.value()
                if self.peek() != ",":
                    break
                self.i += 1
        self.take("]")


def verify(folder):
    names = ["level", "unmodified", "copy", "backup", "final"]
    with ExitStack() as files:
        readers = [Reader(files.enter_context((folder / (name + ".adofai")).open(encoding="utf-8-sig"))) for name in names]
        for r in readers:
            r.section("angleData")
        floats = Struct("<f")
        for floor, values in enumerate(zip(*(r.items() for r in readers), strict=True), 1):
            old, new, *edited = values
            assert floats.pack(old) == floats.pack(new), floor
            expected = 105 if floor == 3000000 else old
            assert all(floats.pack(x) == floats.pack(expected) for x in edited), floor
        assert floor == 6770912
        for r in readers:
            r.section("settings")
        settings = readers[0].value()
        assert settings["version"] == 15 and settings["legacyTween"] and settings["disableV15Features"]
        settings["version"] = 19
        for r in readers[1:]:
            assert r.value() == settings, r.file.name
        for r in readers:
            r.section("actions")
        original, clean, *writes = [r.items() for r in readers]
        speeds = []
        previous = -1
        for count, event in enumerate(original, 1):
            floor = event["floor"]
            assert floor >= previous and next(clean) == event, (count, event)
            previous = floor
            if floor == 27473 and event["eventType"] == "SetSpeed":
                speeds.append(event)
            if floor == 3000000:
                assert event == {"floor": floor, "eventType": "Twirl"}
                expected = [
                    dict(floor=floor, eventType="EditorComment", comment="VT31 edited"),
                    dict(floor=floor, eventType="PositionTrack", positionOffset=[1, 2],
                         relativeTo=[0, "ThisTile"], justThisTile=False, editorOnly=False),
                    dict(floor=floor, eventType="SetSpeed", speedType="Multiplier",
                         beatsPerMinute=100, bpmMultiplier=1.125, angleOffset=0),
                ]
                for write in writes:
                    assert [next(write) for _ in expected] == expected
            else:
                for write in writes:
                    assert next(write) == event, (count, event)
        assert count == 6182039 and all(next(it, None) is None for it in [clean, *writes])
        assert len(speeds) == 2 and speeds[0]["beatsPerMinute"] == 8000 and speeds[1]["bpmMultiplier"] == 2
        for r in readers:
            r.section("decorations")
            assert r.value() == []
            r.take("}")
            assert not r.peek()
    print("Seedbean 4 outputs: 6,770,912 angles, v19 settings, 6,182,039 original / 6,182,041 edited actions PASS")


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
