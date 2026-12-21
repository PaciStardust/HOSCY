# REWORK IN PROGRESS
For the following reasons this project is currently being rewritten from the ground up:
- The original is reliant on WPF and other Windows-Only components
- The project started development with 1 year of experience, leading to an unmaintainable mess
- As a personal challenge to try out things

## Current Rework Status
- Implementing final set of features and cleaning up code pre-testing

**If you wish to view the code of the current release version, refer to any tag lower than v1**

## Contributing
**This project reflects my efforts to improve, learn, and create. Any code/PR/issue/etc created/co-authored/assisted by LLM/Gen-AI will be removed without response. If you disagree with this please seek out another project to use or contribute to. This is not a topic I will have debates over or make exceptions for. For the sake of accessibility this statements excludes accessibility tooling such as translators and speech transcriptors.**

- **For all interaction with this project:** Please be kind and respectful.
- **For bugs:** Please try your best to describe the problem you are encountering and how it happened / how one might reproduce it. There should be plenty of logs to provide additional information.
- **For requests:** When asking for new features or changes to existing ones, a description of what the expected outcome is, what options would be appreciated and what the reasoning behind the request is woule be optimal.

## AppImage Build Instructions
Locally building an AppImage can be done easiest by installing Nix and using the provided flake.
### Updating Dependencies and Flake
Before generating the AppImage, make sure the NuGet dependencies in `flake-deps-xyz.json` are up to date by running
```
nix flake update
```
to update the flake and then for UI
```
nix build .#default.fetch-deps
./result ./flake-deps-ui.json
```
or for CLI
```
nix build .#cli.fetch-deps
./result ./flake-deps-cli.json
```
to update the NuGet package information file.
### Building the AppImage Itself
To build the AppImage finally run the following for UI
```
nix bundle --bundler github:ralismark/nix-appimage .# -L
```
or for CLI
```
nix bundle --bundler github:ralismark/nix-appimage .#cli -L
```
### Testing in a VM
A very simple VM with Gnome and both Ui and Cli installed can be created by running:
```
nixos-rebuild build-vm --flake .#test-vm
```
Running `HoscyUi` / `HoscyCli` within the VM will start the tool.

# HOSCY (Old version)
HOSCY is a free and Open-Source tool with many utilities for communication and OSC aimed at making communication and use of OSC easier

Need help setting this up? Check the **[Quickstart Guide](https://github.com/PaciStardust/HOSCY/wiki/Quickstart-Guide)**

If you wish to contribute or need support, join the **[Discord](https://discord.gg/pxwGHvfcxs)**

## Features
- **Speech Recognition**
	- Windows Speech Recognition
	- Locally running AI *(Thanks to [WHISPER](https://github.com/Const-me/Whisper) & [VOSK](https://alphacephei.com/vosk/))*
	- Azure Cognitive Services
	- Most external APIs *(Provided they use raw audio data)*
- **Utility for communicating**
	- A manual textbox for input with preset support
	- A customizable system for displaying Text on VRChats chatbox
	- Integrated Text-to-Speech support
- **Translation** of whatever you say using an external API of your choice
- **OSC** ***(Open Sound Control)*** **Support** using [CoreOsc](https://github.com/PaciStardust/CoreOSC-UTF8)
	- Configurable routing of incomming OSC data
	- Sending out OSC data
	- Creation of your own OSC command sequences
	- Support for **[OSCQuery](https://github.com/vrchat-community/vrc-oscquery-lib)**
	- Counters for any parameter and AFK detection
- **Media control** using Voice:
	- Simple and non-intrusive "Now Playing" display 

## Credits
- **[CoreOSC](https://github.com/PaciStardust/CoreOSC-UTF8)** by ValdemarOrn and Dalesjo for sending and receiving OSC Data
- **[OSCQuery](https://github.com/vrchat-community/vrc-oscquery-lib)** by VRChat for OSC-Service communication
- **[VOSK](https://alphacephei.com/vosk/)** by AlphaCephei for local AI speech recognition
- **[Azure Cognitive Services](https://azure.microsoft.com/en-us/services/cognitive-services/)** for API speech recognition
- **[Const-me](https://github.com/Const-me)** for creating a usable C# whisper wrapper
- **[AuroraNemoia](https://github.com/AuroraNemoia)** for branding *(Logo, Name)*
- **[Hyblocker](https://github.com/hyblocker)** for providing assistance when I got stuck
- **[Realmlist](https://linktr.ee/Realmlist)** for providing assistance and API keys for testing
- **[M.O.O.N](https://twitter.com/MOONVRCHAT)** for creating a youtube tutorial and sfx for muting and unmuting
- **[DrBlackRat](https://twitter.com/DrBlackRat)** for creating the Avatar 3.0 menu for VRChat use
