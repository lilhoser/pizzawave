#!/usr/bin/env python3
"""OpenAI-compatible faster-whisper transcription server for PizzaWave."""

from __future__ import annotations

import argparse
import asyncio
import os
import struct
import tempfile
import time
import zlib
from pathlib import Path
from typing import Optional

import uvicorn
from fastapi import APIRouter, FastAPI, File, Form, HTTPException, Request, UploadFile
from fastapi.routing import APIRoute
from faster_whisper import WhisperModel


app = FastAPI(title="PizzaWave faster-whisper transcription server")
model_lock = asyncio.Lock()
state: dict[str, object] = {
    "model": None,
    "model_name": "",
    "device": "",
    "compute_type": "",
    "language": "en",
    "vad_filter": False,
    "beam_size": 5,
    "temperature": 0.0,
    "repetition_penalty": 1.0,
    "no_repeat_ngram_size": 0,
    "condition_on_previous_text": False,
    "compression_ratio_threshold": 2.4,
    "log_prob_threshold": -1.0,
    "no_speech_threshold": 0.6,
    "started_at": time.time(),
    "requests": 0,
    "packed_requests": 0,
    "failures": 0,
    "api_key": "",
    "max_upload_mb": 64,
}


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run a faster-whisper HTTP transcription server.")
    parser.add_argument("--host", default=os.environ.get("PIZZAWAVE_FW_HOST", "0.0.0.0"))
    parser.add_argument("--port", type=int, default=int(os.environ.get("PIZZAWAVE_FW_PORT", "9187")))
    parser.add_argument("--model", default=os.environ.get("PIZZAWAVE_FW_MODEL", "small"))
    parser.add_argument("--device", default=os.environ.get("PIZZAWAVE_FW_DEVICE", "cuda"))
    parser.add_argument("--compute-type", default=os.environ.get("PIZZAWAVE_FW_COMPUTE_TYPE", "float16"))
    parser.add_argument("--cpu-threads", type=int, default=int(os.environ.get("PIZZAWAVE_FW_CPU_THREADS", "4")))
    parser.add_argument("--workers", type=int, default=int(os.environ.get("PIZZAWAVE_FW_WORKERS", "1")))
    parser.add_argument("--language", default=os.environ.get("PIZZAWAVE_FW_LANGUAGE", "en"))
    parser.add_argument("--vad-filter", action="store_true", default=os.environ.get("PIZZAWAVE_FW_VAD_FILTER", "").lower() == "true")
    parser.add_argument("--beam-size", type=int, default=int(os.environ.get("PIZZAWAVE_FW_BEAM_SIZE", "5")))
    parser.add_argument("--temperature", type=float, default=float(os.environ.get("PIZZAWAVE_FW_TEMPERATURE", "0")))
    parser.add_argument("--repetition-penalty", type=float, default=float(os.environ.get("PIZZAWAVE_FW_REPETITION_PENALTY", "1.0")))
    parser.add_argument("--no-repeat-ngram-size", type=int, default=int(os.environ.get("PIZZAWAVE_FW_NO_REPEAT_NGRAM_SIZE", "0")))
    parser.add_argument("--condition-on-previous-text", action="store_true", default=os.environ.get("PIZZAWAVE_FW_CONDITION_ON_PREVIOUS_TEXT", "").lower() == "true")
    parser.add_argument("--compression-ratio-threshold", type=float, default=float(os.environ.get("PIZZAWAVE_FW_COMPRESSION_RATIO_THRESHOLD", "2.4")))
    parser.add_argument("--log-prob-threshold", type=float, default=float(os.environ.get("PIZZAWAVE_FW_LOG_PROB_THRESHOLD", "-1.0")))
    parser.add_argument("--no-speech-threshold", type=float, default=float(os.environ.get("PIZZAWAVE_FW_NO_SPEECH_THRESHOLD", "0.6")))
    parser.add_argument("--api-key", default=os.environ.get("PIZZAWAVE_FW_API_KEY", os.environ.get("PIZZAWAVE_TRANSCRIBE_TOKEN", "")))
    parser.add_argument("--max-upload-mb", type=int, default=int(os.environ.get("PIZZAWAVE_FW_MAX_UPLOAD_MB", "64")))
    parser.add_argument("--log-level", default=os.environ.get("PIZZAWAVE_FW_LOG_LEVEL", "info"))
    return parser.parse_args()


def load_model(args: argparse.Namespace) -> None:
    started = time.perf_counter()
    model = WhisperModel(
        args.model,
        device=args.device,
        compute_type=args.compute_type,
        cpu_threads=max(1, args.cpu_threads),
        num_workers=max(1, args.workers),
    )
    state.update(
        {
            "model": model,
            "model_name": args.model,
            "device": args.device,
            "compute_type": args.compute_type,
            "language": args.language.strip() or None,
            "vad_filter": bool(args.vad_filter),
            "beam_size": max(1, args.beam_size),
            "temperature": args.temperature,
            "repetition_penalty": args.repetition_penalty,
            "no_repeat_ngram_size": max(0, args.no_repeat_ngram_size),
            "condition_on_previous_text": bool(args.condition_on_previous_text),
            "compression_ratio_threshold": args.compression_ratio_threshold,
            "log_prob_threshold": args.log_prob_threshold,
            "no_speech_threshold": args.no_speech_threshold,
            "model_load_seconds": round(time.perf_counter() - started, 3),
            "api_key": args.api_key.strip(),
            "max_upload_mb": max(1, args.max_upload_mb),
        }
    )


def require_auth(request: Request) -> None:
    api_key = str(state.get("api_key") or "")
    if not api_key:
        return
    header = request.headers.get("authorization", "")
    prefix = "Bearer "
    if not header.lower().startswith(prefix.lower()) or header[len(prefix) :].strip() != api_key:
        raise HTTPException(status_code=401, detail="missing or invalid bearer token")


@app.get("/health")
def health() -> dict[str, object]:
    return {
        "ok": state["model"] is not None,
        "model": state["model_name"],
        "device": state["device"],
        "compute_type": state["compute_type"],
        "language": state["language"],
        "vad_filter": state["vad_filter"],
        "beam_size": state["beam_size"],
        "temperature": state["temperature"],
        "repetition_penalty": state["repetition_penalty"],
        "no_repeat_ngram_size": state["no_repeat_ngram_size"],
        "condition_on_previous_text": state["condition_on_previous_text"],
        "compression_ratio_threshold": state["compression_ratio_threshold"],
        "log_prob_threshold": state["log_prob_threshold"],
        "no_speech_threshold": state["no_speech_threshold"],
        "uptime_seconds": round(time.time() - float(state["started_at"]), 1),
        "requests": state["requests"],
        "packed_requests": state["packed_requests"],
        "audio_upload_encodings": [PACKED_AUDIO],
        "failures": state["failures"],
        "auth_required": bool(state.get("api_key")),
        "max_upload_mb": state["max_upload_mb"],
        "model_load_seconds": state.get("model_load_seconds", 0),
    }


@app.get("/v1/models")
def models() -> dict[str, object]:
    model_name = str(state["model_name"] or "faster-whisper")
    return {"object": "list", "data": [{"id": model_name, "object": "model", "owned_by": "pizzawave"}]}


PACKED_AUDIO = "pcm16-zlib-v1"
MAX_PACKED_WAV_BYTES = 4 * 1024 * 1024
_WAV_HEADER = struct.Struct("<4sI4s4sIHHIIHH4sI")


def unpack_wav(payload: bytes, upload_limit: int) -> bytearray:
    """Restore one exact mono WAV, bounding both the coded and expanded sizes."""
    limit = min(MAX_PACKED_WAV_BYTES, upload_limit)
    if len(payload) > limit:
        raise HTTPException(status_code=413, detail="packed upload too large")
    stream = zlib.decompressobj()
    try:
        # One byte for the repeat count and one for overflow detection.
        frame = stream.decompress(payload, limit + 2)
    except zlib.error as exc:
        raise HTTPException(status_code=400, detail="invalid packed stream") from exc
    if len(frame) > limit + 1 or stream.unconsumed_tail:
        raise HTTPException(status_code=413, detail="expanded upload too large")
    if not stream.eof or stream.unused_data or len(frame) < 47:
        raise HTTPException(status_code=400, detail="truncated or trailing packed data")

    riff, size, wave, fmt, fmt_size, codec, channels, rate, bps, align, bits, data, length = _WAV_HEADER.unpack_from(frame)
    repeat = frame[44]
    if size + 8 > limit or length + 44 > limit:
        raise HTTPException(status_code=413, detail="restored WAV too large")
    trailer_length = size + 8 - _WAV_HEADER.size - length
    if (riff != b"RIFF" or trailer_length < 0 or wave != b"WAVE" or fmt != b"fmt "
            or fmt_size != 16 or codec != 1 or channels != 1 or rate not in (8000, 16000)
            or bps != rate * 2 or align != 2 or bits != 16 or data != b"data"
            or repeat not in (1, 2) or (repeat == 2 and rate != 16000)
            or not length or length % (2 * repeat) or len(frame) != 45 + length // repeat + trailer_length):
        raise HTTPException(status_code=400, detail="invalid packed PCM header or length")
    count = length // (repeat * 2)
    cursor = 45 + 2 * count
    trailer = memoryview(frame)[cursor:]
    # Verify all RIFF chunks before allocating or passing the file to the decoder.
    chunk_count = 0
    while cursor < len(frame):
        if chunk_count >= 64 or len(frame) - cursor < 8:
            raise HTTPException(status_code=400, detail="invalid trailing WAV chunk")
        tag, n = struct.unpack_from("<4sI", frame, cursor)
        cursor += 8 + n + (n & 1)
        if tag in (b"data", b"fmt ") or cursor > len(frame):
            raise HTTPException(status_code=400, detail="invalid trailing WAV chunk")
        chunk_count += 1

    wav = bytearray(size + 8)
    wav[:44] = frame[:44]
    wav[44 + length:] = trailer
    planes = memoryview(frame)[45:45 + 2 * count]
    for offset in range(44, 44 + 2 * repeat, 2):
        wav[offset:44 + length:2 * repeat] = planes[:count]
        wav[offset + 1:44 + length:2 * repeat] = planes[count:]
    return wav


class _PackedUploadRoute(APIRoute):
    """Check the fixed-length envelope before FastAPI spools any multipart file."""

    def get_route_handler(self):
        handler = super().get_route_handler()

        async def guarded(request: Request):
            require_auth(request)
            sizes = request.headers.getlist("content-length")
            if (len(sizes) != 1 or "transfer-encoding" in request.headers
                    or not sizes[0].isascii() or not sizes[0].isdecimal()):
                raise HTTPException(status_code=411, detail="packed uploads require Content-Length")
            limit = min(MAX_PACKED_WAV_BYTES, int(state["max_upload_mb"]) * 1024 * 1024)
            # HTTP framing enforces the length. Allow 16 KiB for boundaries and fields.
            if len(sizes[0]) > 10 or int(sizes[0]) > limit + 16 * 1024:
                raise HTTPException(status_code=413, detail="packed request too large")
            return await handler(request)

        return guarded


packed_router = APIRouter(route_class=_PackedUploadRoute)


@packed_router.post(f"/v1/audio/transcriptions/{PACKED_AUDIO}")
async def packed_transcriptions(
    request: Request,
    file: UploadFile = File(...),
    model: Optional[str] = Form(default=None),
    language: Optional[str] = Form(default=None),
    response_format: Optional[str] = Form(default=None),
) -> dict[str, object] | str:
    return await _transcribe(request, file, model, language, response_format, packed=True)


app.include_router(packed_router)


@app.post("/v1/audio/transcriptions")
async def transcriptions(
    request: Request,
    file: UploadFile = File(...),
    model: Optional[str] = Form(default=None),
    language: Optional[str] = Form(default=None),
    response_format: Optional[str] = Form(default=None),
) -> dict[str, object] | str:
    return await _transcribe(request, file, model, language, response_format, packed=False)


async def _transcribe(request: Request, file: UploadFile, model: Optional[str], language: Optional[str],
                      response_format: Optional[str], *, packed: bool) -> dict[str, object] | str:
    require_auth(request)
    whisper_model = state.get("model")
    if whisper_model is None:
        raise HTTPException(status_code=503, detail="faster-whisper model is not loaded")

    suffix = ".wav" if packed else Path(file.filename or "call.wav").suffix or ".wav"
    limit = int(state["max_upload_mb"]) * 1024 * 1024
    started = time.perf_counter()
    temp_path = ""
    try:
        with tempfile.NamedTemporaryFile(delete=False, suffix=suffix) as handle:
            temp_path = handle.name
            if packed:
                payload = await file.read(min(MAX_PACKED_WAV_BYTES, limit) + 1)
                handle.write(await asyncio.to_thread(unpack_wav, payload, limit))
            else:
                while True:
                    chunk = await file.read(1024 * 1024)
                    if not chunk:
                        break
                    if handle.tell() + len(chunk) > limit:
                        raise HTTPException(status_code=413, detail="uploaded audio exceeds configured size limit")
                    handle.write(chunk)

        async with model_lock:
            segments, info = await asyncio.to_thread(
                whisper_model.transcribe,
                temp_path,
                language=language or state["language"] or None,
                beam_size=int(state["beam_size"]),
                temperature=float(state["temperature"]),
                repetition_penalty=float(state["repetition_penalty"]),
                no_repeat_ngram_size=int(state["no_repeat_ngram_size"]),
                condition_on_previous_text=bool(state["condition_on_previous_text"]),
                compression_ratio_threshold=float(state["compression_ratio_threshold"]),
                log_prob_threshold=float(state["log_prob_threshold"]),
                no_speech_threshold=float(state["no_speech_threshold"]),
                vad_filter=bool(state["vad_filter"]),
            )
            materialized_segments = list(segments)
            text = " ".join(segment.text.strip() for segment in materialized_segments).strip()

        elapsed = time.perf_counter() - started
        state["requests"] = int(state["requests"]) + 1
        if packed:
            state["packed_requests"] = int(state["packed_requests"]) + 1
        duration = float(getattr(info, "duration", 0.0) or 0.0)
        if response_format == "text":
            return text
        return {
            "text": text,
            "model": model or state["model_name"],
            "duration": duration,
            "language": getattr(info, "language", None),
            "transcription_seconds": round(elapsed, 3),
            "realtime_factor": round(elapsed / duration, 4) if duration > 0 else None,
            "segments": len(materialized_segments),
            "avg_logprob": round(
                sum(float(getattr(segment, "avg_logprob", 0.0) or 0.0) for segment in materialized_segments) / len(materialized_segments),
                4,
            )
            if materialized_segments
            else None,
            "no_speech_prob": round(
                max(float(getattr(segment, "no_speech_prob", 0.0) or 0.0) for segment in materialized_segments),
                4,
            )
            if materialized_segments
            else None,
            "compression_ratio": round(
                max(float(getattr(segment, "compression_ratio", 0.0) or 0.0) for segment in materialized_segments),
                4,
            )
            if materialized_segments
            else None,
            "parameters": {
                "device": state["device"],
                "compute_type": state["compute_type"],
                "vad_filter": state["vad_filter"],
                "beam_size": state["beam_size"],
                "temperature": state["temperature"],
                "repetition_penalty": state["repetition_penalty"],
                "no_repeat_ngram_size": state["no_repeat_ngram_size"],
                "condition_on_previous_text": state["condition_on_previous_text"],
                "compression_ratio_threshold": state["compression_ratio_threshold"],
                "log_prob_threshold": state["log_prob_threshold"],
                "no_speech_threshold": state["no_speech_threshold"],
            },
        }
    except HTTPException:
        raise
    except Exception as exc:  # noqa: BLE001
        state["failures"] = int(state["failures"]) + 1
        raise HTTPException(status_code=500, detail=str(exc)) from exc
    finally:
        if temp_path:
            try:
                os.unlink(temp_path)
            except OSError:
                pass


def main() -> None:
    args = parse_args()
    load_model(args)
    uvicorn.run(app, host=args.host, port=args.port, log_level=args.log_level)


if __name__ == "__main__":
    main()
