// ProfilesView.swift — plan.md Task 14 (2026-12-13): profiles + login screen.
//
// MIRRORS (read-only reference repo):
// - Connect.ui.lib.core/NewProfileForm.cs — region picker (ERegion -> the __regions
//   display-name table), "with pre-Amazon user name" checkbox (enabled for de/uk/us only,
//   allowPreAmazonAccount), "Create login URL" (ConfigBuildNewLoginUri -> mblc_login_begin)
//   + open-in-browser (btnOpenBrowser -> ShellExecute.File -> NSWorkspace here) + copy URL
//   (btnCopy), the pasted-URL field (textBox2) completing device registration
//   (ConfigParseExternalLoginResponseAsync -> mblc_login_complete), and the result
//   messages (MsgNewProfileSucc / MsgNewProfileInvalidUrl / MsgNewProfileRegistrationFailed).
//   The existing-profiles warning (MsgExistingAccount/MsgExistingAccounts) is shown as a
//   non-blocking banner before the URL is created, like the original's MsgBox.
// - Connect.ui.lib.core/ManageProfilesForm.cs — the profile list with account/device
//   labels, "Use selected profile" (ChangeProfileAsync -> mblc_profile_select), Remove with
//   the MsgRemProfileQuestion confirmation + MsgRemProfileOk/Warn/Error results, and the
//   "Encrypt configuration" checkbox with its MsgConfigUnencrypted confirmation.
//
// DOCUMENTED DEVIATIONS:
// - "Rename ..." (account-alias editing) is omitted: account aliases are not part of the
//   Task 11 facade surface (MblcApi.profile_select passes aliasChanged = false). The list
//   tag uses the account name in the original's "{alias}; {region}" tag position.
// - The original completes registration automatically on text change (textBox2_TextChanged,
//   async void); here an explicit "Complete" button triggers it (plan Task 14 wording).
// - MsgBox dialogs become inline banners / confirmationDialog sheets (SwiftUI equivalents).
// - mblc_login_complete returns only a status (no profile key): the success message's
//   account/device details come from re-listing profiles and diffing the ids.

import SwiftUI
import AppKit
import MBLC

struct ProfilesView: View {
  @ObservedObject private var bridge = CoreBridge.shared

  // New-profile form state (NewProfileForm mirrors).
  @State private var showNewProfileForm = false
  @State private var regionSelection: Int? = nil       // comBoxRegion.SelectedIndex (-1 = none)
  @State private var preAmazonUsername = false         // ckBoxPreAmazonUsername
  @State private var loginURL: String? = nil           // textBox1
  @State private var pastedURL = ""                    // textBox2
  @State private var loginBusy = false

  // Manage-profiles state (ManageProfilesForm mirrors).
  @State private var profiles: [MblcProfile] = []
  @State private var selectedProfileID: MblcProfile.ID? = nil
  @State private var encryptConfiguration = false      // ckBoxEncrypt

  // MsgBox-equivalent banners / confirmations.
  @State private var infoMessage: String?
  @State private var warningMessage: String?
  @State private var errorMessage: String?
  @State private var profileToRemove: MblcProfile?
  @State private var askingUnencrypted = false

  var body: some View {
    ScrollView {
      VStack(alignment: .leading, spacing: 16) {
        HStack {
          Text("Profiles")
            .font(.largeTitle.bold())
          Spacer()
          Button(showNewProfileForm ? "Hide new profile" : "Add new …") {
            showNewProfileForm.toggle()
          }
        }

        banner

        manageProfilesGroup
        if showNewProfileForm {
          newProfileGroup
        }

        Spacer(minLength: 0)
      }
      .padding(20)
    }
    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    .onAppear {
      Task { @MainActor in
        await loadProfiles()
        await loadEncryptConfiguration()
      }
    }
    .onChange(of: bridge.currentProfileHandle) { _, _ in
      Task { @MainActor in await loadProfiles() }
    }
    .confirmationDialog("Remove Profile", isPresented: Binding(
      get: { profileToRemove != nil },
      set: { if !$0 { profileToRemove = nil } }), titleVisibility: .visible) {
      Button("Yes", role: .destructive) {
        if let profile = profileToRemove {
          profileToRemove = nil
          Task { @MainActor in await removeProfile(profile) }
        }
      }
      Button("No", role: .cancel) { profileToRemove = nil }
    } message: {
      if let profile = profileToRemove {
        Text(removeQuestion(for: profile))
      }
    }
    .confirmationDialog("Manage profiles", isPresented: $askingUnencrypted) {
      Button("Yes", role: .destructive) {
        askingUnencrypted = false
        Task { @MainActor in await persistEncryptConfiguration(false) }
      }
      Button("No", role: .cancel) {
        askingUnencrypted = false
        encryptConfiguration = true // revert (original ResourceGuard behaviour)
      }
    } message: {
      Text("Unencrypted configuration data is a security risk!\n\n"
        + "Leave the configuration encrypted unless you know exactly what you are doing. \n\n"
        + "Saving as unencrypted, plain text, are you sure?") // MsgConfigUnencrypted
    }
  }

  // MARK: - Banners

  @ViewBuilder
  private var banner: some View {
    if let info = infoMessage {
      Text(info)
        .font(.callout)
        .foregroundStyle(.green)
        .textSelection(.enabled)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(10)
        .background(.green.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
    }
    if let warning = warningMessage {
      Text(warning)
        .font(.callout)
        .foregroundStyle(.orange)
        .textSelection(.enabled)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(10)
        .background(.orange.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
    }
    if let error = errorMessage {
      Text(error)
        .font(.callout)
        .foregroundStyle(.red)
        .textSelection(.enabled)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(10)
        .background(.red.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
    }
  }

  // MARK: - Manage profiles (ManageProfilesForm)

  private var manageProfilesGroup: some View {
    GroupBox("Profile settings") {
      VStack(alignment: .leading, spacing: 10) {
        Text("Profile account alias and region / domain") // label1
          .font(.callout)
          .foregroundStyle(.secondary)

        if profiles.isEmpty {
          Text("No profiles registered — use \"Add new …\" to sign in with an Audible account.")
            .font(.callout)
            .foregroundStyle(.tertiary)
        } else {
          List(selection: $selectedProfileID) {
            ForEach(profiles) { profile in
              HStack {
                Text(profileTag(profile))
                if profile.isCurrent {
                  Text("(current)")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                }
                Spacer()
              }
              .tag(profile.id)
            }
          }
          .frame(height: min(220, max(80, CGFloat(profiles.count) * 28)))

          if let selected = selectedProfile {
            // lblAccount / lblDevice (selection labels).
            HStack(spacing: 16) {
              Label("Account: \(selected.accountName ?? "?")", systemImage: "person")
              Label("Device: \(selected.deviceName ?? "?")", systemImage: "desktopcomputer")
            }
            .font(.callout)
          }

          HStack(spacing: 10) {
            // label2 "Use selected profile" + btnOK (ChangeProfileAsync).
            Button("Use selected profile") {
              Task { @MainActor in await useSelectedProfile() }
            }
            .disabled(selectedProfile == nil)

            Button("Remove") { profileToRemove = selectedProfile }
              .disabled(selectedProfile == nil)
          }

          Toggle("Encrypt configuration", isOn: Binding(
            get: { encryptConfiguration },
            set: { newValue in
              if newValue {
                Task { @MainActor in await persistEncryptConfiguration(true) }
              } else {
                askingUnencrypted = true // confirmation first (original checkbox flow)
              }
            }))
          .toggleStyle(.checkbox)
        }
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(8)
    }
  }

  // MARK: - New profile (NewProfileForm)

  private var newProfileGroup: some View {
    GroupBox("New profile") {
      VStack(alignment: .leading, spacing: 10) {
        // lblRegion1 + comBoxRegion (ERegion display names; SelectedIndex -1 = unselected).
        HStack {
          Text("Region / domain")
          Picker("", selection: $regionSelection) {
            ForEach(0..<RegionCatalog.displayNames.count, id: \.self) { ordinal in
              Text(RegionCatalog.displayNames[ordinal]).tag(Optional(ordinal))
            }
          }
          .labelsHidden()
          .frame(maxWidth: 260)
        }

        // ckBoxPreAmazonUsername — enabled for de/uk/us only (allowPreAmazonAccount).
        Toggle("with pre-Amazon user name", isOn: $preAmazonUsername)
          .toggleStyle(.checkbox)
          .disabled(!RegionCatalog.allowsPreAmazonUsername(
            Int32(regionSelection ?? -1)))

        Button("Sign in") {
          Task { @MainActor in await createLoginURL() }
        }
        .disabled(regionSelection == nil || loginBusy)
        .keyboardShortcut(.defaultAction)

        if loginBusy {
          HStack(spacing: 8) {
            ProgressView().controlSize(.small)
            Text("Registering device ...") // blocking mblc_login_complete (up to 120 s)
              .font(.callout)
              .foregroundStyle(.secondary)
          }
        }

        if let url = loginURL {
          // panelCreateUrl2 mirror: the URL, browser/copy affordances, paste instruction.
          Text(url)
            .font(.caption.monospaced())
            .textSelection(.enabled)
            .lineLimit(3)
            .truncationMode(.middle)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(8)
            .background(.quaternary, in: RoundedRectangle(cornerRadius: 6))
          HStack(spacing: 10) {
            Button("Open URL in default web browser") {
              if let u = URL(string: url) { NSWorkspace.shared.open(u) }
            }
            Button("Copy URL to clipboard") {
              NSPasteboard.general.clearContents()
              NSPasteboard.general.setString(url, forType: .string)
            }
          }
          Text("Copy/paste URL from that page into the text box below.") // lblPaste2
            .font(.callout)
            .foregroundStyle(.secondary)
          HStack {
            TextField("Paste URL", text: $pastedURL)
              .textFieldStyle(.roundedBorder)
            Button("Complete") {
              Task { @MainActor in await completeLogin() }
            }
            .disabled(pastedURL.isEmpty || loginBusy)
          }
        }
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(8)
    }
  }

  // MARK: - Actions

  private var selectedProfile: MblcProfile? {
    profiles.first { $0.id == selectedProfileID }
  }

  private func profileTag(_ profile: MblcProfile) -> String {
    // ManageProfilesForm.createTag: "{alias}; {region}" — alias not exposed by the facade,
    // so the account name fills the tag (documented deviation).
    "\(profile.accountName ?? "?"); \(RegionCatalog.name(profile.region))"
  }

  private func removeQuestion(for profile: MblcProfile) -> String {
    // MsgRemProfileQuestion.
    "Remove profile for\nregion/domain \"\(RegionCatalog.shortName(profile.region))\", \n"
      + "account \"\(profile.accountName ?? "?")\"?\n\n"
      + "Associated device: \"\(profile.deviceName ?? "?")\"\n"
      + "should be deregistered via Amazon account management."
  }

  private func loadProfiles() async {
    do {
      profiles = try await bridge.profiles()
      if let id = selectedProfileID, !profiles.contains(where: { $0.id == id }) {
        selectedProfileID = nil
      }
      // Reflect the core's current profile (e.g. the launch auto-select) in the list: highlight
      // its row and show its Account/Device labels. Never clobbers a manual selection — only
      // fills the highlight when nothing is selected.
      if selectedProfileID == nil, let current = profiles.first(where: { $0.isCurrent }) {
        selectedProfileID = current.id
      }
      errorMessage = nil
    } catch {
      errorMessage = "Could not load profiles — \(error)"
    }
  }

  private func loadEncryptConfiguration() async {
    do {
      encryptConfiguration = try await bridge.getSettingInt(
        MBLC_SETTING_ENCRYPT_CONFIGURATION) != 0
    } catch {
      errorMessage = "Could not load settings — \(error)"
    }
  }

  private func persistEncryptConfiguration(_ value: Bool) async {
    do {
      try await bridge.setSettingInt(MBLC_SETTING_ENCRYPT_CONFIGURATION, value ? 1 : 0)
      encryptConfiguration = value
      errorMessage = nil
    } catch {
      errorMessage = "Could not save the encrypt-configuration setting — \(error)"
    }
  }

  private func createLoginURL() async {
    guard let region = regionSelection else { return }
    let ordinal = Int32(region)

    // NewProfileForm.btnCreateUrl_Click: warn about existing profiles for the region,
    // then build the URI (ConfigBuildNewLoginUri -> mblc_login_begin).
    let sameRegion = profiles.filter { $0.region == ordinal }
    if !sameRegion.isEmpty {
      let names = sameRegion.compactMap { $0.accountName }.joined(separator: ",")
      warningMessage = sameRegion.count == 1
        ? "A previous profile exists for region/domain \"\(RegionCatalog.shortName(ordinal))\"\n"
          + "and account \"\(names)\".\n"
          + "Signing in with the same account will overwrite that profile."
        : "Previous profiles exist for region/domain \"\(RegionCatalog.shortName(ordinal))\"\n"
          + "and accounts \"\(names)\".\n"
          + "Signing in with one of the same accounts will overwrite that profile."
    } else {
      warningMessage = nil
    }

    do {
      let url = try await bridge.beginLogin(region: ordinal,
                                            withPreAmazonUsername: preAmazonUsername)
      loginURL = url
      errorMessage = nil
      // btnOpenBrowser mirror (ShellExecute.File -> NSWorkspace).
      if let u = URL(string: url) {
        NSWorkspace.shared.open(u)
      }
    } catch {
      errorMessage = "Create login URL failed — \(error)"
    }
  }

  private func completeLogin() async {
    loginBusy = true
    let knownIDs = Set(profiles.map { $0.id })
    defer { loginBusy = false }
    do {
      try await bridge.completeLogin(pastedUrl: pastedURL)
      // Success: re-list and diff for the new profile's account/device (the facade returns
      // only a status). MsgNewProfileSucc wording.
      await loadProfiles()
      let created = profiles.first { !knownIDs.contains($0.id) } ?? profiles.first
      infoMessage = "Success. New profile created.\n"
        + "Region / domain: \"\(created.map { RegionCatalog.shortName($0.region) } ?? "?")\"\n"
        + "Account: \(created?.accountName ?? "?")\n"
        + "Device: \"\(created?.deviceName ?? "?")\""
      warningMessage = nil
      pastedURL = ""
      loginURL = nil
      showNewProfileForm = false
      selectedProfileID = created?.id
    } catch let error as MblcCallError
      where error.status == MBLC_ERR_INVALID_ARG.rawValue {
      // MsgNewProfileInvalidUrl (unparseable URL / begin not called first).
      errorMessage = "Invalid URL.\nPlease try again."
    } catch {
      // MsgNewProfileRegistrationFailed + the facade's last_error detail.
      errorMessage = "Device registration failed. — \(error)"
    }
  }

  private func useSelectedProfile() async {
    guard let profile = selectedProfile else { return }
    do {
      _ = try await bridge.selectProfile(configId: Int32(clamping: profile.id),
                                         region: profile.region)
      infoMessage = "Profile selected: \(profile.accountName ?? "?") "
        + "(\(RegionCatalog.name(profile.region)))."
      await loadProfiles()
    } catch {
      errorMessage = "Profile selection failed — \(error)"
    }
  }

  private func removeProfile(_ profile: MblcProfile) async {
    do {
      try await bridge.removeProfile(configId: Int32(clamping: profile.id),
                                     region: profile.region)
      // MsgRemProfileOk (the facade collapses succ/deregistrationFailed into MBLC_OK).
      infoMessage = "Profile removed.\n\nAssociated device \"\(profile.deviceName ?? "?")\"\n"
        + "should be deregistered via Amazon account management."
      selectedProfileID = nil
      await loadProfiles()
    } catch {
      errorMessage = "Remove profile failed. — \(error)" // MsgRemProfileError
    }
  }
}

#Preview {
  ProfilesView()
}