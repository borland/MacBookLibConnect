# MacBookLibConnect

**[Book Lib Connect](https://github.com/audiamus/BookLibConnect)**. BookLibConnect is a standalone Audible audiobook downloader / decrypter written in C# as a WinForms desktop app for Windows only.

This is a macOS port of it, so macOS users can download audio books without needing a separate Windows PC or Virtual Machine.

![Screenshot of Convert page](./Convert-Screenshot.png)

## Installation

1. Download the latest [release](https://github.com/borland/MacBookLibConnect/releases)
2. Unzip the zip file
3. The app is not notarized, so you'll need to remove the quarantine attribute by running `xattr -r -d com.apple.quarantine ./MacBookLibConnect.app`
4. Run the application (you may want to drag it to your Mac's `Applications` folder first)

## Getting started

1. On first run, you'll be presented with the **Profiles** screen. You won't have any profiles, so you'll need to click **Add new...**
2. Select your audible region and click **Sign in**
3. Your web browser will open on an amazon/audible login. Log in to your amazon account using your normal credentials.
4. **The login will appear to fail. This is expected**. You'll be put on a page that says something like "page could not be found". What you need to do here is copy the url of that failure page from your browser back into the textbox in the app, and hit the **Complete** button. You should now be signed in.
5. Click **Use selected profile**.
6. Now switch to the **Library** screen and press **Resync**. You should see your list of audible purchases appear.
7. Now switch to the **Settings** screen and make sure you have `Download Folder` and `Export Folder` set to valid folder paths
8. Now switch to the **Convert** screen. From here you can select one or more audio books and press **Run**. The app will download them for you.

_Disclaimer: This app mirrors the UI of the original Windows BookLibConnect. Other than fixing bugs I have not introduced any design or interaction changes myself; Please do not hold me responsible for the UI._

## The nature of this repository

This was created as an experiment in working with local AI Models. Specifically Qwen4.

**If you are ever reading this in the context of any potential assessment of my development skills or design abilities, please consider that I did not write (nor read) any of the code here.**

**It is entirely AI written, and the AI output was heavily influenced by the code structure and style of the original audiamus BookLibConnect source. This was an intentional choice for the project to evaluate the capabilities of Qwen4.**

I had experimented with previous models such as Qwen3.6, 3.8 with various different flavours, and while I'm aware that many others have had good success with these, for me, on my M4 Max MacBook Pro with 64gb of RAM, none of them had been good enough on the quality per-unit-of-time to be worth using for non-trivial things.

- `Qwen3.6-35B-A3B` and derivatives such as Ornith were fast enough, and quality was decent, but still not good enough for what I was looking for.
- I tried `Qwen3.8-27B`, which many people said had much higher quality output, but it was simply too slow for the time and patience I had, so I gave up on it early.
- Now, `Qwen4-35B-A3B` is out. In initial small tests it seemed like it was both slightly faster, and much smarter than Qwenb3.6, so I wanted to give it a larger task to see how it turned out.

I had long been wanting to have a version of BookLibConnect that I could run on my mac, so I thought I would try using Qwen4 for it.

### Porting strategy

Initially I thought about translating the whole app to Swift. However that would introduce a lot of accidental complexity, dealing with differences in things like networking. It would also make things that much harder if I wanted to in future have a Linux version, or do something else.

So I went with the following:
- Keep the core `audiamus` code in C#, but compile it as a **.NET 11 Native-AOT** library.
- Create a native **SwiftUI** front end which calls the native library.
- An interop/bridge layer using C functions, allowing SwiftUI to call into the .NET code (which, thanks to AOT, is fully native and does not require any additional dependencies)

### Results

It worked!

The port was orchestrated as a series of tasks, each given to a subagent. `plan.md` contains the plan which was initially written by a survey subagent, and then subsequent subagents implemented each one. The main parent agent acted as an orchestrator/verifier; the strategy was deliberately designed such that I could cancel/kill the process at any time and resume it later.

The initial porting process ran continuously for around 8 hours (mostly overnight) It produced a mostly-functional app but there were some UI bugs which I spent maybe an hour the next day iterating on fixing.

**All work was done by `Qwen4-35B-A3B` on my Mac except for one very small bugfix around profile loading which I used Claude Opus, as Qwen was not able to resolve it.** The Opus fix incurred roughly $2 USD in token cost at standard API pricing rates. The rest cost nothing as it was entirely local.

I used oMLX to run the local model, and Claude Code connected to it as the harness.

## Code structure and detail

See [code-structure.md](./code-structure.md) in which Qwen captured lots of detail about how things fit together.

## Prerequisites

- **.NET 11 SDK** with Native-AOT support (the `osx-arm64` runtime pack / ILCompiler). The solution
  pins the SDK via `src/global.json` (`11.0.100`, `rollForward: latestFeature`). Built/tested with
  SDK **11.0.100**.
- **Xcode** — the project targets **macOS 15.0**; built/tested with **Xcode 27.2** / Swift 6.x on
  macOS 27.x (Apple Silicon, `osx-arm64`).
- **XcodeGen** (only if you change `macos/project.yml` — the generated `.xcodeproj` is committed, so
  a plain `xcodebuild` works out of the box). Built with XcodeGen **2.49.1**.
- Network access to nuget.org for the first restore (AAXClean, Microsoft.Data.Sqlite, xUnit are not
  in a fresh NuGet cache).

## Building the app locally

Run `./build.sh` on an Apple Silicon mac with Xcode and the .NET 11 SDK's installed, as above.

For more detailed instructions such as building the C# library and running tests, refer to [code-structure.md#building](./code-structure.md#building)
