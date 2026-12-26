# Atril changelog

Format based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Versions follow [semantic versioning](https://semver.org/): MAJOR.MINOR.PATCH.

## [Unreleased]

### Fixed
- **New versions show up sooner.** Atril only looked for updates when it opened and every 6 hours, so a version published
  a moment later went unnoticed. Now it also looks when you come back to its window and every half hour.

## [1.4.0] - 2026-12-26

### Added
- **PDF to EPUB.** The new **PDF to EPUB** button converts PDF files of this computer and adds them to the library, with
  their chapters, images, program listings and cover. It works on this computer, without online services.
- **The PDF is deleted only if everything is right.** Each EPUB is compared with its PDF page by page and opened in the
  reader; if every check passes, the PDF goes to the Recycle Bin. If something fails, the PDF stays and Atril says why.
  Scanned PDFs, books with many formulas and PDFs with unreadable text are always kept.

## [1.3.1] - 2026-11-09

### Fixed
- **Update button (Windows).** Installing an update always failed with "Atril's folder is in use": the update script
  started inside Atril's program folder (where the Start menu shortcut opens Atril), and Windows doesn't let a folder be
  renamed while it is a process's current directory. The script now runs from the temporary folder.

## [1.3.0] - 2026-11-09

### Added
- **Highlights.** Select text while reading and pick a color (yellow, green, blue or pink) to highlight it. Highlights
  are saved with the book and are still there after closing the book or Atril, in page and scroll layout and with any
  background. Tap a highlight to change its color, copy its text or remove it. The new **Highlights** button lists all of
  a book's highlights in reading order, with chapter and position; tap one to jump to it.

## [1.2.0] - 2026-11-09

### Added
- **Remember the Synology password** (optional, ticked by default in the sign-in form). It is saved encrypted in
  `%LOCALAPPDATA%\Atril\synology-login.json` with ASP.NET Core Data Protection; on Windows its keys are protected with
  DPAPI, tied to your Windows account. Atril signs in by itself when it starts. **Sign out** forgets it, and so does
  a password the NAS rejects.
- **Duplicate check** before adding or downloading a book. A book is already in the library when it has: the same file,
  the same ISBN (ISBN-10 and ISBN-13 are compared), the same publisher identifier and title, or the same title and author
  with the same length (estimated pages and number of sections). Atril says so and doesn't add it or download it again.
  Books on the Synology are checked by name and size before downloading, and fully after downloading, before saving.
- **Categories by knowledge area and topic** (e.g. *Computing & IT → Programming*), based on Thema, the international book
  subject standard. Taken from the EPUB's subject codes (BISAC, Thema) or subject words when present; otherwise guessed
  from the title, description and text (English and Spanish). Filter the library by area and change a book's area by hand.
  Books already in the library are sorted automatically the first time.
- **In-app updates.** Atril checks this project's GitHub Releases when it opens (and every 6 hours) and, when there's
  a new version, shows what changed in every version since yours. In the Windows app, **Update now** downloads it,
  checks it, installs it and opens Atril again (your books and settings are kept; if something fails, the previous
  version is restored). The browser version links to the release page. **Check for updates** next to the version number.
- `.github/workflows/release.yml`: every `vX.Y.Z` tag publishes a GitHub Release with the Windows app
  (`Atril-Windows-x64.zip`, `Atril-Windows-arm64.zip`), the browser version and the notes from this CHANGELOG.
- `windows/install.ps1`: builds the Windows app and installs it as a normal program, without the Microsoft Store
  (Start menu shortcut, "Open with" for `.epub` files, entry in Settings → Apps to uninstall).
- Every GitHub Release includes a portable Windows app (`Atril-Windows-x64.zip`) that runs without installing.

## [1.1.0] - 2026-09-29

### Added
- **Windows app for the Microsoft Store** (`windows/`): its own window with WebView2, no browser or console.
  It runs the Atril server on a random 127.0.0.1 port, protected with a per-session token.
- MSIX package (x64 and ARM64) with `windows/package.ps1` and in every GitHub Release.
- Double-clicking an `.epub` in File Explorer opens it in Atril (in the same window if Atril is already open).
- Windows folder picker to choose the books folder.
- Privacy policy (`PRIVACY.md`) and Store publishing guide (`windows/STORE.md`).

### Changed
- **Everything is now in English**: user interface, sample book, code, file and class names, API routes,
  scripts and documentation. Libraries and settings saved by earlier versions keep working.
- The version now lives in `Directory.Build.props`, shared by the web and Windows apps.
- The server logic moved from `Program.cs` to `AtrilServer.cs` so both apps use it.
- Synology setting `CarpetaLibros` is now `BooksFolder` (the old name is still read).

## [1.0.0] - 2026-09-29

First version.

### Added
- EPUB library with covers, reading progress and a sample book.
- Reader with page or scroll layout, light/sepia/night backgrounds, font and size, line spacing, table of contents and progress bar.
- Books folder of your choice: EPUB files you open or download are saved there; files copied into it show up automatically. Books can be moved when changing folders.
- Synology connection through QuickConnect (home network, internet or relay) or a fixed address. Sign-in from the app, with two-step verification. The password is only kept in memory.
- Download books from the NAS into the local folder, skipping the ones already there.
- Version number shown in the app and in the health endpoint.
- Protection against publishing credentials: pre-commit hook, GitHub Actions check and private settings in `appsettings.Local.json`.
- Automatic GitHub Releases for Windows, macOS and Linux when a `vX.Y.Z` tag is pushed.

### Fixed
- Books whose CSS contains characters outside Latin-1 didn't open (`btoa` in epub.js).
- `replaceCss` error when importing books.
