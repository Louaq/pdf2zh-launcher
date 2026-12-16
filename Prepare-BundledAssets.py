"""Prepare the assets used by the pinned BabelDOC runtime in retryable stages."""

import asyncio
import json
import logging
import sys
from pathlib import Path

import httpx
from babeldoc.assets.assets import (
    download_all_cmaps_async,
    download_all_fonts_async,
    get_doclayout_onnx_model_path_async,
)
from tiktoken import encoding_for_model

PROTOCOL_PREFIX = "@@PDF2ZH@@ "


def emit(event: str, **fields: object) -> None:
    payload = {"event": event, **fields}
    print(PROTOCOL_PREFIX + json.dumps(payload, ensure_ascii=False), flush=True)


async def prepare(prefix: Path) -> None:
    model_ready = prefix / ".pdf2zh-model-ready"
    fonts_ready = prefix / ".pdf2zh-fonts-ready"
    async with httpx.AsyncClient() as client:
        if not model_ready.is_file():
            emit("stage", stage="model", status="running")
            encoding_for_model("gpt-4o")
            await get_doclayout_onnx_model_path_async(client)
            model_ready.touch()
        emit("stage", stage="model", status="done")

        if not fonts_ready.is_file():
            emit("stage", stage="fonts", status="running")
            await asyncio.gather(
                download_all_fonts_async(client),
                download_all_cmaps_async(client),
            )
            fonts_ready.touch()
        emit("stage", stage="fonts", status="done")


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    try:
        asyncio.run(prepare(Path(sys.argv[1])))
    except Exception as error:
        emit("error", message=f"模型或字体准备失败：{error}")
        raise
