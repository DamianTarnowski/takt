# Security

Takt reads files from strangers, so a file that breaks it is a security bug. Please report privately, not in a public issue: open the **Security** tab of this repository and choose **Report a vulnerability**. If you can, attach the file.

These count:

- an exception from `Recording` or `RecordingInfo` caused by the content of a file,
- a hang, or time and memory out of proportion to `RecordingLimits`,
- a recording that plays longer than `MaxDuration` and is accepted all the same,
- sound in the result that did not come from the file.

A bug in a decoder that shows only through Takt counts too; we pass it on to [OneAudio](https://github.com/recursive-ai-oss/oneaudio-csharp). Fixes go into the newest version only.
