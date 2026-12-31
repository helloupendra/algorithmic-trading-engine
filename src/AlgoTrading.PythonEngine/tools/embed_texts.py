"""
The desk's own embedding model: texts in, vectors out, on this machine's CPU.

    python tools/embed_texts.py --download   # once: fetch the weights (134 MB) and check them
    python tools/embed_texts.py              # serve: one JSON request a line on stdin, one JSON answer a line on stdout

The API starts it on the first text (LocalEmbeddingProcess), keeps it while it is used and closes its stdin when it is
not; it ends with its stdin, so none is left behind when the API stops. Serving never touches the network: without the
weights it says so and exits.

    -> {"kind": "query" | "passage", "texts": ["..."]}
    <- {"vectors": [[...], ...], "tokens": 123}   or   {"error": "..."}

The first line it writes, once the model is loaded, is {"ready": true, "model": ..., "dimensions": 384}.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
from pathlib import Path
from typing import List, Sequence, Tuple

MODEL = "BAAI/bge-small-en-v1.5"
#: The Hugging Face commit the weights are read at. LocalEmbeddingProcess.cs looks for the same one.
REVISION = "5c38ec7c405ec4b44b94cc5a9bb96e735b38267a"
WEIGHTS_SHA256 = "3c9f31665447c8911517620762200d2245a2518d6e7208acc78cd9db317e21ad"
FILES = ["config.json", "model.safetensors", "tokenizer.json", "tokenizer_config.json", "special_tokens_map.json", "vocab.txt"]
#: Beside the news model's weights: in the repo's data/, ignored by git, so a redeploy keeps them.
MODEL_DIR = Path(__file__).resolve().parents[3] / "data" / "models" / "huggingface"
#: What the model's card says goes before a question; a passage is embedded as it is.
QUERY_PREFIX = "Represent this sentence for searching relevant passages: "
MAX_TOKENS = 512
BATCH = 16
THREADS = 2                  # of the server's four: the desk's own work comes first (see os.nice below)
NOT_INSTALLED = 3


class NotInstalled(RuntimeError):
    pass


def snapshot(cache_dir: Path = MODEL_DIR) -> Path:
    return cache_dir / ("models--" + MODEL.replace("/", "--")) / "snapshots" / REVISION


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as fh:
        for block in iter(lambda: fh.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def download(cache_dir: Path = MODEL_DIR) -> Path:
    os.environ.setdefault("HF_HUB_DISABLE_TELEMETRY", "1")
    from huggingface_hub import snapshot_download
    folder = Path(snapshot_download(MODEL, revision=REVISION, cache_dir=str(cache_dir), allow_patterns=FILES))
    found = sha256(folder / "model.safetensors")
    if found != WEIGHTS_SHA256:
        raise RuntimeError(f"model.safetensors is not the file expected (sha256 {found})")
    return folder


class Embedder:
    def __init__(self, folder: Path, threads: int = THREADS):
        if not (folder / "model.safetensors").exists():
            raise NotInstalled(f"{MODEL} is not on this machine ({folder}); python tools/embed_texts.py --download fetches it")
        os.environ["HF_HUB_OFFLINE"] = "1"
        os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")
        import torch
        from transformers import AutoModel, AutoTokenizer
        from transformers.utils import logging as hf_logging
        hf_logging.set_verbosity_error()
        hf_logging.disable_progress_bar()
        torch.set_num_threads(threads)
        self._torch = torch
        self._tokenizer = AutoTokenizer.from_pretrained(str(folder), local_files_only=True)
        self._model = AutoModel.from_pretrained(str(folder), local_files_only=True)
        self._model.eval()
        self.dimensions = int(self._model.config.hidden_size)

    def embed(self, texts: Sequence[str], kind: str) -> Tuple[List[List[float]], int]:
        """Unit vectors in the order of ``texts``, and the tokens read."""
        torch = self._torch
        texts = [(QUERY_PREFIX if kind == "query" else "") + (t if t.strip() else "(empty)") for t in texts]
        vectors: List[List[float]] = [[] for _ in texts]
        tokens = 0
        # Like lengths together: a batch is padded to its longest text, and padding costs as much as words.
        order = sorted(range(len(texts)), key=lambda i: len(texts[i]))
        with torch.inference_mode():
            for start in range(0, len(order), BATCH):
                rows = order[start:start + BATCH]
                encoded = self._tokenizer([texts[i] for i in rows], padding=True, truncation=True,
                                          max_length=MAX_TOKENS, return_tensors="pt")
                tokens += int(encoded["attention_mask"].sum())
                first = self._model(**encoded).last_hidden_state[:, 0]      # this model's vector is its first token's
                for i, v in zip(rows, torch.nn.functional.normalize(first, dim=1).tolist()):
                    vectors[i] = [round(x, 6) for x in v]
        return vectors, tokens


def answer(embedder: Embedder, line: str) -> dict:
    try:
        request = json.loads(line)
        kind, texts = request["kind"], request["texts"]
        if kind not in ("query", "passage") or not isinstance(texts, list) or not all(isinstance(t, str) for t in texts):
            raise ValueError("a request is {kind: query | passage, texts: [string, ...]}")
        vectors, tokens = embedder.embed(texts, kind)
        return {"vectors": vectors, "tokens": tokens}
    except Exception as ex:                                  # one bad request must not end the others
        return {"error": f"{type(ex).__name__}: {ex}"[:300]}


def serve(folder: Path) -> int:
    # Only answers go to the pipe the API reads: anything a library prints goes to stderr.
    out, sys.stdout = sys.stdout, sys.stderr
    try:
        os.nice(10)
    except (AttributeError, OSError):
        pass
    try:
        embedder = Embedder(folder)
    except NotInstalled as ex:
        print(json.dumps({"error": str(ex)}), file=out, flush=True)
        return NOT_INSTALLED
    print(json.dumps({"ready": True, "model": MODEL, "dimensions": embedder.dimensions}), file=out, flush=True)
    for line in sys.stdin:
        if line.strip():
            print(json.dumps(answer(embedder, line)), file=out, flush=True)
    return 0


def main(argv: Sequence[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="The desk's own embedding model.")
    ap.add_argument("--download", action="store_true", help="fetch the weights once, check them and exit")
    args = ap.parse_args(argv)
    if args.download:
        folder = download()
        print(f"{MODEL} at {REVISION[:12]}: {sum(f.stat().st_size for f in folder.iterdir()) / 1e6:.0f} MB in {folder}, checksum ok")
        return 0
    return serve(snapshot())


if __name__ == "__main__":
    sys.exit(main())
