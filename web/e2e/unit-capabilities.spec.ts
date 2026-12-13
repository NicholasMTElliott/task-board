import { test, expect } from "@playwright/test";
import { capabilityPhrase, missingPhrase, requirementText, waitTag } from "../src/board";
import type { CapabilityWait } from "../src/api";

// Pure function tests: no browser, no server. Desktop project only (phone projects grep @phone).

const wait = (missing: string[]): CapabilityWait => ({ reason: "capability", missing, workers: 1, needsOwner: false });

test.describe("requirement words (P4-2)", () => {
  test("known names get a plain form", () => {
    expect(requirementText("gpu")).toBe("a GPU");
    expect(requirementText("docker")).toBe("Docker");
    expect(requirementText("ram>=16")).toBe("16 GB of memory");
    expect(requirementText("vram>=12")).toBe("12 GB of GPU memory");
    expect(requirementText("cpu>=8")).toBe("8 CPU cores");
    expect(requirementText("harness:claude")).toBe("the Claude harness");
    expect(requirementText("harness:codex")).toBe("the Codex harness");
    expect(requirementText("harness:qwen")).toBe("the local Qwen harness");
    expect(requirementText("os:linux")).toBe("Linux");
    expect(requirementText("os:macos")).toBe("macOS");
    expect(requirementText("executor:stub")).toBe("the stub executor");
  });

  test("an owner tag is shown as it is, never interpreted", () => {
    expect(requirementText("godot")).toBe("godot");
    expect(requirementText("<b>x</b>")).toBe("<b>x</b>");
    expect(requirementText("harness:gemini")).toBe("harness:gemini"); // not ours to guess
  });

  test("lists read like a sentence", () => {
    expect(missingPhrase([])).toBe("");
    expect(missingPhrase(["gpu"])).toBe("a GPU");
    expect(missingPhrase(["gpu", "vram>=12"])).toBe("a GPU and 12 GB of GPU memory");
    expect(missingPhrase(["docker", "godot", "gpu"])).toBe("Docker, godot and a GPU");
  });

  test("the tag and the short form say the same thing", () => {
    expect(waitTag(wait(["gpu"]))).toBe("Waiting for a worker with a GPU");
    expect(waitTag(wait(["godot"]))).toBe("Waiting for a worker with godot");
    expect(capabilityPhrase(wait(["gpu"]))).toBe("waiting for a worker with a GPU");
  });
});
