"""Prepare the assets used by the pinned BabelDOC runtime in retryable stages."""

import asyncio
import logging
from pathlib import Path
import sys

import httpx
from babeldoc.assets.assets import (
    download_all_cmaps_async,
    download_all_fonts_async,
    get_doclayout_onnx_model_path_async,
)
from tiktoken import encoding_for_model


async def prepare(prefix: Path) -> None:
    model_ready = prefix / ".pdf2zh-model-ready"
    fonts_ready = prefix / ".pdf2zh-fonts-ready"
    async with httpx.AsyncClient() as client:
        if not model_ready.is_file():
            print("[PDF2ZH_STAGE] model running", flush=True)
            encoding_for_model("gpt-4o")
            await get_doclayout_onnx_model_path_async(client)
            model_ready.touch()
        print("[PDF2ZH_STAGE] model done", flush=True)

        if not fonts_ready.is_file():
            print("[PDF2ZH_STAGE] fonts running", flush=True)
            await asyncio.gather(
                download_all_fonts_async(client),
                download_all_cmaps_async(client),
            )
            fonts_ready.touch()
        print("[PDF2ZH_STAGE] fonts done", flush=True)


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    asyncio.run(prepare(Path(sys.argv[1])))
