"""Safe local Antigravity SDK bridge for PhoneBox wireless remote AI access."""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys


def emit(payload: dict) -> int:
    sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
    sys.stdout.flush()
    return 0 if payload.get("ok") else 1


def check_sdk() -> dict:
    import importlib.util

    has_gemini_key = bool(os.environ.get("GEMINI_API_KEY", "").strip() or os.environ.get("GOOGLE_API_KEY", "").strip())
    # Use find_spec first so status checks do not pay a multi-second cold gRPC import penalty.
    installed = importlib.util.find_spec("google.antigravity") is not None
    if not installed:
        return {"ok": False, "sdkInstalled": False, "hasGeminiKey": has_gemini_key, "error": "google.antigravity package not found"}
    return {
        "ok": True,
        "sdkInstalled": True,
        "hasGeminiKey": has_gemini_key,
    }


async def run_prompt(args: argparse.Namespace, prompt: str) -> dict:
    import google.antigravity as ag

    allowed_tools = [
        ag.BuiltinTools.VIEW_FILE,
        ag.BuiltinTools.LIST_DIR,
        ag.BuiltinTools.SEARCH_DIR,
        ag.BuiltinTools.FIND_FILE,
        ag.BuiltinTools.FINISH,
    ]
    if args.allow_write:
        allowed_tools.extend([ag.BuiltinTools.CREATE_FILE, ag.BuiltinTools.EDIT_FILE])

    # Remote prompts never receive RUN_COMMAND capability for safety.
    caps = ag.CapabilitiesConfig(enabled_tools=allowed_tools, enable_subagents=False)
    ws_dir = os.path.abspath(args.workspace or os.getcwd())
    if not os.path.isdir(ws_dir):
        ws_dir = os.path.expanduser("~")

    sys_hint = (
        "You are assisting the laptop owner remotely via PhoneBox on their Android phone. "
        "Keep answers concise, factual, and easy to read on a mobile screen. "
        + ("File creation/editing is enabled for this confirmed request." if args.allow_write else "Read-only mode: do not attempt edits or shell commands.")
    )

    if args.target == "antigravity-ollama":
        ollama_kwargs: dict = {
            "model": args.model or "llama3.2",
            "base_url": args.base_url or "http://127.0.0.1:11434/v1",
            "system_instructions": sys_hint,
            "capabilities": caps,
            "workspaces": [ws_dir],
        }
        if args.conversation_id:
            ollama_kwargs["conversation_id"] = args.conversation_id
            ollama_kwargs["session_continuation_mode"] = ag.types.SessionContinuationMode.CREATE_OR_RESUME
        cfg = ag.LocalOpenAIAgentConfig(**ollama_kwargs)
    else:
        api_key = os.environ.get("GEMINI_API_KEY", "").strip() or os.environ.get("GOOGLE_API_KEY", "").strip() or None
        if not api_key:
            return {
                "ok": False,
                "needsKey": True,
                "error": "Set GEMINI_API_KEY in %APPDATA%\\PhoneBox\\.env (or Settings) to prompt Antigravity directly, or select Ollama / View Antigravity Sessions.",
            }
        cfg_kwargs: dict = {
            "api_key": api_key,
            "system_instructions": sys_hint,
            "capabilities": caps,
            "workspaces": [ws_dir],
        }
        if args.model:
            cfg_kwargs["model"] = args.model
        if args.conversation_id:
            cfg_kwargs["conversation_id"] = args.conversation_id
            cfg_kwargs["session_continuation_mode"] = ag.types.SessionContinuationMode.CREATE_OR_RESUME
        cfg = ag.LocalAgentConfig(**cfg_kwargs)

    async with ag.Agent(cfg) as agent:
        response = await asyncio.wait_for(agent.chat(prompt), timeout=80.0)
        text = (await asyncio.wait_for(response.text(), timeout=20.0)).strip()
        return {
            "ok": True,
            "output": text or "(Antigravity returned an empty reply.)",
            "conversationId": getattr(agent, "conversation_id", None) or args.conversation_id or "",
            "readOnly": not args.allow_write,
        }


def main() -> int:
    parser = argparse.ArgumentParser(description="PhoneBox Antigravity SDK bridge")
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--target", default="antigravity")
    parser.add_argument("--workspace", default="")
    parser.add_argument("--model", default="")
    parser.add_argument("--base-url", default="")
    parser.add_argument("--conversation-id", default="")
    parser.add_argument("--allow-write", action="store_true")
    args = parser.parse_args()

    if args.check:
        return emit(check_sdk())

    prompt = sys.stdin.read().strip()
    if not prompt:
        return emit({"ok": False, "error": "Prompt cannot be empty."})

    try:
        result = asyncio.run(run_prompt(args, prompt))
        return emit(result)
    except Exception as exc:
        msg = str(exc)
        needs_key = "GEMINI_API_KEY" in msg or "API key" in msg
        return emit({"ok": False, "needsKey": needs_key, "error": msg})


if __name__ == "__main__":
    raise SystemExit(main())
