"""Exercise both upload routes over ASGI without a model download or live endpoint."""
from contextlib import ExitStack
import hashlib
import importlib.util
import io
from pathlib import Path
import struct
import sys
import types
import unittest
from unittest.mock import patch
import wave
import zlib

from fastapi.testclient import TestClient


script = Path(__file__).parents[1] / "remote_faster_whisper_server.py"
spec = importlib.util.spec_from_file_location("remote_faster_whisper_server", script)
server = importlib.util.module_from_spec(spec)
with patch.dict(sys.modules, {"faster_whisper": types.SimpleNamespace(WhisperModel=None)}):
    spec.loader.exec_module(server)

PLAIN = "/v1/audio/transcriptions"
PACKED = PLAIN + "/pcm16-zlib-v1"
AUTH = {"Authorization": "Bearer test-token"}


def fixture(rate=16000, repeat=2):
    raw = struct.pack("<hhhhh", -32768, 32767, -1, 0, 257) * 501
    data = b"".join(raw[i:i+2] * repeat for i in range(0, len(raw), 2))
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wav:
        wav.setparams((1, 2, rate, 0, "NONE", ""))
        wav.writeframes(data)
    original = buf.getvalue()
    frame = original[:44] + bytes([repeat]) + raw[::2] + raw[1::2]
    return original, frame


class DummyRecognizer:
    def __init__(self):
        self.calls = []

    def transcribe(self, path, **options):
        self.calls.append((Path(path).read_bytes(), Path(path), options))
        return iter([types.SimpleNamespace(text="sample")]), types.SimpleNamespace(duration=1, language="en")


class RemoteUploadTests(unittest.TestCase):
    def setUp(self):
        self.recognizer = DummyRecognizer()
        stack = ExitStack()
        self.addCleanup(stack.close)
        stack.enter_context(patch.dict(server.state, model=self.recognizer, api_key="test-token", model_name="small",
                                       requests=0, packed_requests=0, failures=0, max_upload_mb=1))
        self.client = stack.enter_context(TestClient(server.app))

    def post(self, data, *, packed=True, auth=True):
        file = ("call.wav.zlib", data, "application/zlib") if packed else ("call.wav", data, "audio/wav")
        return self.client.post(PACKED if packed else PLAIN, files={"file": file},
                                data={"model": "small", "language": "en"}, headers=AUTH if auth else {})

    def test_frame_matches_dotnet_encoder_fixture(self):
        wav, frame = fixture(16000, 2)
        self.assertEqual(hashlib.sha256(frame).hexdigest().upper(),
                         "092F8CA1BAA86857C5BA5EBD2C108C3BA6729C638B6B03285BA36F6270A630A1")
        self.assertEqual(server.unpack_wav(zlib.compress(frame), 1024 * 1024), wav)

    def test_envelope_rejected_before_multipart_processing(self):
        def body():
            raise AssertionError("unaccepted body consumed")
            yield b""

        for headers, expected in (({}, 401), (AUTH, 411), ({**AUTH, "Content-Length": "2097152"}, 413)):
            with self.subTest(expected=expected):
                response = self.client.post(PACKED, headers=headers, content=body())
                self.assertEqual(response.status_code, expected)
        self.assertEqual(self.recognizer.calls, [])

    def test_same_input_and_options_on_both_routes(self):
        health = self.client.get("/health").json()
        self.assertEqual(health["audio_upload_encodings"], ["pcm16-zlib-v1"])
        for rate, repeat in ((8000, 1), (16000, 2), (16000, 1)):
            with self.subTest(rate=rate, repeat=repeat):
                wav, frame = fixture(rate, repeat)
                a = self.post(wav, packed=False)
                b = self.post(zlib.compress(frame, 1))
                self.assertEqual((a.status_code, b.status_code), (200, 200))
                self.assertEqual(a.json()["text"], "sample")
                self.assertEqual(a.json()["parameters"], b.json()["parameters"])
                first, second = self.recognizer.calls[-2:]
                self.assertEqual(first[0], wav)
                self.assertEqual(second[0], wav)
                self.assertEqual(first[2], second[2])
                self.assertEqual(second[1].suffix, ".wav")
                self.assertFalse(first[1].exists() or second[1].exists())
        health = self.client.get("/health").json()
        self.assertEqual((health["requests"], health["packed_requests"]), (6, 3))

    def test_recorder_tags_padding_and_invalid_extra_chunks(self):
        for rate, repeat in ((8000, 1), (16000, 2)):
            wav, frame = fixture(rate, repeat)
            tail = b"id3 " + struct.pack("<I", 3) + b"tag\x7f" + b"LIST" + struct.pack("<I", 2) + b"ok"
            for more, status in ((tail, 200), (tail[:-2], 400),
                                 (tail.replace(b"id3 ", b"data"), 400), (b"JUNK\0\0\0\0" * 65, 400)):
                header = b"RIFF" + struct.pack("<I", len(wav) - 8 + len(more))
                response = self.post(zlib.compress(header + frame[8:] + more))
                self.assertEqual(response.status_code, status)
                if status == 200:
                    self.assertEqual(self.recognizer.calls[-1][0], header + wav[8:] + more)
        self.assertEqual(len(self.recognizer.calls), 2)

    def test_auth_and_model_readiness_apply_before_decode(self):
        for packed in (False, True):
            self.assertEqual(self.post(b"invalid", auth=False, packed=packed).status_code, 401)
        server.state["model"] = None
        for packed in (False, True):
            self.assertEqual(self.post(b"invalid", packed=packed).status_code, 503)
        self.assertEqual(self.recognizer.calls, [])

    def test_reject_corrupt_headers_inconsistent_layout_and_trailing_stream(self):
        _, frame = fixture()
        packed = zlib.compress(frame)
        bad = [b"", b"garbage", packed[:-1], packed + b"\x00", packed + packed, zlib.compress(frame[:-1]),
               zlib.compress(frame[:45]), zlib.compress(fixture(8000, 2)[1])]
        for offset in (0, 4, 8, 12, 16, 20, 22, 24, 28, 32, 34, 36, 40, 44):
            edited = bytearray(frame)
            edited[offset] ^= 1
            bad.append(zlib.compress(edited))
        for i, data in enumerate(bad):
            with self.subTest(sample=i):
                self.assertEqual(self.post(data).status_code, 400)
        self.assertEqual(self.recognizer.calls, [])

    def test_bounds_coded_stream_inflated_frame_and_reconstructed_audio(self):
        limit = 1024 * 1024
        _, frame = fixture()
        too_large = bytearray(frame)
        struct.pack_into("<I", too_large, 40, limit)
        for data in (b"\x00" * (limit + 1), zlib.compress(b"X" * (limit + 2)), zlib.compress(too_large)):
            self.assertEqual(self.post(data).status_code, 413)
        self.assertEqual(self.recognizer.calls, [])
        limit = server.MAX_PACKED_WAV_BYTES
        server.state["max_upload_mb"] = 64
        self.assertEqual(self.post(zlib.compress(b"X" * (limit + 2))).status_code, 413)
        self.assertEqual(self.recognizer.calls, [])


if __name__ == "__main__":
    unittest.main()
