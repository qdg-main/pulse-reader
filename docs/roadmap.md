# Project roadmap

[Pulse Reader 1.0.0](https://github.com/qdg-main/pulse-reader/releases/tag/v1.0.0) is available for Windows. The current focus is testing selection capture, window monitoring and speech playback in everyday use.

## Completed foundation

- [x] Add Windows voice selection, speed, volume, and preview
- [x] Audit cold-start and warm speech latency
- [x] Add start-with-Windows support
- [x] Add floating playback controls
- [x] Add automatic placement, dragging, and window- or monitor-relative pinning
- [x] Add deterministic reading-unit analysis and an evaluation corpus
- [x] Connect reading-unit navigation and restart controls to playback
- [x] Apply conservative spoken-text preparation after original-versus-prepared listening tests
- [x] Benchmark and integrate an optional local context classifier for approved pronunciations
- [x] Add UI Automation text capture fallback
- [x] Add optional window-monitoring mode
- [x] Scope monitoring to identifiable conversations and preserve queued replies across follow-up questions
- [x] Follow rolling chat lists and keep separate posts with similar wording intact

## Testing and release readiness

Use the [window monitoring guide](configuration.md#window-monitoring) to check
the expected behaviour in each application. Test the final installer and
portable packages separately from the local Release build. The
[updater qualification record](updater-qualification-20261030.md) documents
previous coverage and limitations.

- [ ] Exercise the Release build in everyday use, including selection capture, playback navigation, window monitoring, and switching applications or conversations
- [ ] Resolve repeatable issues found during testing, with regression tests and listening checks where needed
- [ ] Test the published Windows x64 build in a clean user profile, including first-run model download, interrupted-download recovery, and later offline use
- [ ] Verify saved settings, hotkey registration, and enabling or disabling start-with-Windows from the intended release location
- [x] Publish version 1.0.0 with installer and portable downloads
- [x] Implement package-flavour-preserving stable release checks and a tray-menu Update action
- [x] Qualify Candidate 29's self-contained copied helper, per-user installer success/failure relaunch and interrupted portable recovery in disposable Windows guests
- [x] Qualify Candidate 31's controlled updater UI flows and obtain maintainer approval of the screenshot walkthrough
- [x] Qualify framework-dependent portable/per-user updates, shipping startup, actual pointer cancellation and self-contained all-users UAC with a different administrator; retain failed-attempt evidence
- [ ] Verify the [update path](updating.md) from the published version to the next stable release, including download and recovery
- [x] Explain [how to request or contribute application support](../README.md#request-or-contribute-support-for-another-application)

Use the [build, test, and publish guide](development.md) for commands. These release checks remain open even where development-build tests have passed.

When reporting an issue, keep the smallest text sample that reproduces it and note the application, speech backend, voice, speed, contextual-pronunciation setting, and build tested. Describe what was expected and what was heard. Remove private content before sharing samples.

## Outside the current plan

- OCR capture for non-selectable text
- Additional opt-in processing for cases the local pipeline cannot handle

Neither is a prerequisite for release. The existing local context classifier remains supported.

## Deliberately deferred

- GPU speech acceleration
- More complete Windows Clipboard History preservation and cleanup
- Advanced pitch, emotion, and pronunciation controls
