# AuSoCom for macOS — v1 Plan

## Goal

Deliver a macOS build of AuSoCom that can open and save existing show files, play audio files in a scene through selected output devices, and operate the ordered show (Back, Start, Next, auto-start, and stop/fade behavior). Discovering and using physical input devices is a stretch goal: include it only if it can be added without delaying or destabilizing file playback.

## Existing foundation

- The desktop UI is already built with Avalonia, and the domain model, scene routing, show navigation, and JSON settings are not inherently Windows-specific.
- `IAudioEngine` remains the platform-independent facade. Windows uses `NAudioEngine`; macOS uses `MacAudioEngine` with PortAudio output and NLayer MP3 decoding.
- The macOS engine discovers stereo output endpoints, supports selected-device preview and file-backed scene routing, and rejects scenes requiring physical capture devices.
- Startup chooses the backend through `AudioEngineFactory`. Recent-file settings use the macOS Application Support directory rather than the read-only app bundle.
- The `osx-arm64` build cross-publishes from Windows. The `.app` bundle target runs on macOS; actual device playback and installation still require verification on a Mac.

## v1 scope

### Required

- Run the existing Avalonia UI on macOS and retain the current Windows behavior.
- Discover active macOS output devices, expose their names in the existing device lists, and support the existing stereo/left/right device variants.
- Let file preview play to the chosen output, including the system-default choice, and support the existing preview controls and file start/end limits.
- Play file-backed scene inputs through the scene routing matrix to the scene's selected output devices. Preserve per-input/output level, mute, delay, fade-in, fade-out, and scene stop behavior where applicable.
- Operate a show using existing show files and scene definitions, including repeated scenes, navigation, manual start, auto-start, and stop-before-transition behavior.
- Open/save existing JSON show files without changing their schema. Handle missing media and unavailable saved devices with actionable errors rather than silently selecting a different endpoint.
- Package and document a usable macOS application for Apple Silicon (`osx-arm64`); investigate Intel (`osx-x64`) compatibility and include it if the chosen audio stack supports it.

### Optional, only if low-risk

- Enumerate physical audio input devices and allow them as scene inputs.
- If capture support is straightforward after output playback is complete, support stereo input first; left/right channel variants are a follow-up within this optional scope.

### Not required for v1

- Stereo Mix/system-audio capture, ASIO, new audio editing features, or redesign of the UI/domain model.
- Guaranteed support for every third-party interface, aggregate device, sample rate, or low-latency workload. Document tested hardware and known limitations.

## Implementation plan

1. **Check macOS build and UI viability**
   - Build the existing project for macOS and launch the Avalonia UI on a real Mac or suitable macOS CI runner.
   - Resolve only macOS-specific build, file-picker, windowing, and path issues required by the v1 workflows.
   - Confirm existing tests and Windows builds remain green; record supported .NET runtime identifiers and SDK prerequisites.
   - **Exit:** application launches on macOS and can open/save a representative existing show file.

2. **Choose and prove the macOS audio backend**
   - Implemented with PortAudioSharp2/PortAudio for output streams and device enumeration, plus NLayer.NAudioSupport for managed MP3 decoding.
   - Platform-specific construction is handled by `AudioEngineFactory`; the existing Windows NAudio backend remains selected on Windows.
   - Cross-publish succeeds for Apple Silicon. The real-device proof (default and selected outputs, stop/dispose, and disconnected-device behavior) remains outstanding because this change was developed on Windows.
   - **Exit:** run the preview and scene acceptance checks on a Mac before considering runtime support verified.

3. **Implement output discovery and file preview**
   - Map macOS output endpoints to stable-enough identifiers for the session and persisted device records; do not assume Windows endpoint IDs are portable across machines or operating systems.
   - Wire endpoint selection into preview playback, replacing the current fallback that ignores the selected device.
   - Preserve preview pause/resume, seek, duration, and start/end behavior, and ensure endpoint/stream resources are released on stop, replacement, and app exit.
   - Refresh devices after the user requests it; gracefully report device removal or selection failure during playback.
   - **Exit:** preview and output-device list work on real macOS output hardware with no regression on Windows.

4. **Implement file-backed scene playback and show operation**
   - Reuse the current scene routing and show workflows; adapt the audio engine so file inputs are mixed and sent to each selected macOS output endpoint, not merely to the default device.
   - Preserve supported routing, channel variants, gains/volumes, mute, delay, fades, and cancellation/stop semantics. Make unsupported configurations explicit instead of silently routing incorrectly.
   - Verify Start, Stop, Back, Next, auto-start, end-of-show behavior, repeated scene entries, and transitions when a prior scene has a fade-out.
   - **Exit:** a representative multi-scene show with file inputs and multiple outputs runs end-to-end from an existing show file.

5. **Add optional physical input capture (scope gate)**
   - Only begin after all required playback acceptance checks pass. First verify input discovery and capture on representative built-in and external devices.
   - Add input capture through the same platform boundary only if it does not compromise output stability, timing, or delivery. Otherwise defer it and state clearly that macOS v1 supports file inputs only.
   - **Exit:** include only tested capture functionality; no placeholder or success-shaped device entries.

6. **Package, document, and release**
   - Publish a macOS application bundle for each supported runtime identifier, choosing a user-installable distribution format (for example, signed/notarized `.app` in a DMG if release infrastructure permits).
   - Determine signing, notarization, Gatekeeper, privacy prompts, and distribution requirements before release; do not claim a signed/notarized installer unless those steps are in place.
   - Document installation, first launch, tested macOS versions/devices, output selection, known limitations, and the status of physical input capture.
   - **Exit:** a clean Mac can install/open the release build and complete the v1 acceptance checklist below.

## Acceptance checklist

- [ ] Existing Windows build and playback behavior remain supported.
- [ ] macOS app launches on each advertised architecture and opens/saves an existing show file.
- [ ] Output list shows available active devices and a system-default option; selected output is actually used for preview playback.
- [ ] Preview supports play, pause/resume, seek, stop, and configured file start/end limits.
- [ ] File-backed scenes route to selected outputs and preserve supported routing, channel, gain, mute, delay, and fade behavior.
- [ ] Show Start/Stop/Back/Next and auto-start transitions behave correctly, including repeated scenes and stop/fade of the previous scene.
- [ ] Missing files, disconnected outputs, and unsupported routing produce visible, actionable errors.
- [ ] Resources are released after stop, device failure, and application exit.
- [ ] Physical input capture is either demonstrated on tested hardware or explicitly deferred from v1.

## Main risks and decisions

- **Audio library support:** PortAudio is now used for macOS output, but the backend has not yet been exercised on real macOS hardware.
- **Multi-output synchronization:** Scene routing can target several outputs; independent device clocks may drift or require resampling. Define and test v1 behavior on the intended hardware, and report unsupported combinations.
- **Device identity:** Endpoint IDs and names can change across machines/reconnections. Reconcile saved device references conservatively and ask the user to select a replacement when necessary.
- **File portability:** Existing show files may contain Windows-style media paths. Preserve the format, but report paths that do not exist on the Mac; do not silently rewrite paths or invent cross-machine path resolution.
- **Distribution:** macOS signing/notarization may require certificates, Apple Developer account access, and CI configuration; treat these as release prerequisites, not audio implementation assumptions.