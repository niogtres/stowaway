import { CircleCheck, Download, ExternalLink, LoaderCircle, RefreshCw, Sparkles } from 'lucide-react'
import { useRouterState } from '@tanstack/react-router'
import { useState } from 'react'
import { Button, Dialog } from '@/components/forms'
import { Card } from '@/components/ui'
import { displayVersion, installBusy, useMe, useSystemInfo, useUpdateActions, useUpdates, type UpdateStatus } from '@/lib/api'
import { renderReleaseNotes } from '@/lib/notes'
import { formatBytes, relativeTime } from '@/lib/utils'

/** "Later" is remembered per version in this browser, so the same release isn't suggested at every visit. */
const laterKey = 'stowaway.update.later'

/**
 * Suggests a newer release once: opens the update dialog when one is available, update suggestions are on, and it
 * wasn't put off already. Also the sidebar's "Update available" link.
 */
export function UpdatePrompt() {
  const updates = useUpdates()
  const [manual, setManual] = useState(false)
  const [prompted, setPrompted] = useState<string | null>(null)
  const [dismissed, setDismissed] = useState(() => localStorage.getItem(laterKey))
  const status = updates.data
  const release = status?.available ?? null
  const suggested = status?.suggest ? release : null

  // Remembered once suggested, so ticking "Don't suggest future updates" in the dialog doesn't snap it shut.
  // Not on About: its Updates card shows the same (and opens the dialog itself when the tray sends someone there).
  const onAbout = useRouterState({ select: (r) => r.location.pathname }) === '/about'
  if (suggested && !onAbout && dismissed !== suggested.version && prompted !== suggested.version) setPrompted(suggested.version)
  const open = manual || (release !== null && prompted === release.version && dismissed !== release.version)

  return (
    <>
      {suggested && (
        <button
          type="button"
          onClick={() => setManual(true)}
          className="mt-1 flex items-center gap-1 text-[11px] font-medium text-accent transition hover:brightness-110"
        >
          <Sparkles className="size-3" /> Update available
        </button>
      )}
      {/* Stays open when "Don't suggest future updates" is ticked in it, until it's closed. */}
      {status && release && (
        <UpdateDialog
          open={open}
          status={status}
          onClose={() => {
            localStorage.setItem(laterKey, release.version)
            setDismissed(release.version)
            setManual(false)
          }}
        />
      )}
    </>
  )
}

/** The available release: what's new, install it (on this computer), or stop suggesting updates. */
export function UpdateDialog({ open, onClose, status }: { open: boolean; onClose: () => void; status: UpdateStatus }) {
  const { setSuggest, install } = useUpdateActions()
  const me = useMe()
  const release = status.available ?? null
  const busy = installBusy(status) || install.isPending
  const remote = me.data?.remote ?? false

  return (
    <Dialog
      open={open}
      onClose={onClose}
      className="w-[min(42rem,calc(100vw-2rem))]"
      title={release ? `Stowaway ${release.version} is available` : 'Stowaway is up to date'}
      description={
        release ? (
          <>
            You have {displayVersion(status.current)}
            {release.publishedAt && <> · released {relativeTime(release.publishedAt)}</>}
          </>
        ) : undefined
      }
      footer={
        <div className="flex w-full flex-wrap items-center gap-3">
          <label className="mr-auto flex items-center gap-2 text-sm text-muted">
            <input
              type="checkbox"
              checked={!status.suggest}
              disabled={setSuggest.isPending}
              onChange={(e) => setSuggest.mutate(!e.target.checked)}
              className="size-4 accent-accent"
            />
            Don't suggest future updates
          </label>
          {release && (
            <a href={release.url} target="_blank" rel="noopener noreferrer" className="inline-flex items-center gap-1.5 rounded-xl px-3.5 py-2 text-sm text-muted transition hover:bg-accent-soft hover:text-fg">
              GitHub <ExternalLink className="size-3.5" />
            </a>
          )}
          <Button onClick={onClose} disabled={busy && status.install.state === 'installing'}>
            Later
          </Button>
          {release?.msiUrl && status.canInstall && !remote && (
            <Button variant="primary" onClick={() => install.mutate()} disabled={busy}>
              <Download className="size-4" /> Install now
            </Button>
          )}
        </div>
      }
    >
      {release && (
        <div className="space-y-4">
          <InstallProgress status={status} error={install.error?.message} />
          {release.notes ? (
            <div
              className="help-prose max-h-[50vh] overflow-y-auto rounded-xl border border-line bg-surface-strong p-4"
              // Rendered with raw HTML escaped, no images, https links only (lib/notes.ts).
              dangerouslySetInnerHTML={{ __html: renderReleaseNotes(release.notes) }}
            />
          ) : (
            <p className="text-sm text-muted">This release has no notes. See GitHub for details.</p>
          )}
          {release.msiUrl && remote && <p className="text-sm text-muted">Updates are installed from the computer Stowaway runs on.</p>}
          {release.msiUrl && !status.canInstall && !remote && (
            <p className="text-sm text-muted">This copy doesn't run as the installed service, so it can't update itself. Download the installer from GitHub.</p>
          )}
          {release.msiUrl && status.canInstall && !remote && status.install.state === 'idle' && (
            <p className="text-xs text-muted">
              Install now downloads the installer ({formatBytes(release.msiSize)}), checks it against the release's checksum and installs it. Backups pause while
              Stowaway restarts, about a minute; nothing else changes.
            </p>
          )}
        </div>
      )}
    </Dialog>
  )
}

function InstallProgress({ status, error }: { status: UpdateStatus; error?: string }) {
  const system = useSystemInfo()
  const { state, percent, version } = status.install
  const done = version && system.data && displayVersion(system.data.version) === version

  if (done) {
    return (
      <div className="flex items-center gap-3 rounded-xl border border-ok/40 bg-ok/10 p-3 text-sm">
        <CircleCheck className="size-4 text-ok" />
        <span className="flex-1">Stowaway {version} is installed.</span>
        <Button variant="primary" onClick={() => window.location.reload()}>
          Reload
        </Button>
      </div>
    )
  }

  const message = error
    ? error
    : state === 'downloading'
      ? `Downloading the installer${percent !== null ? ` (${percent}%)` : ''}…`
      : state === 'verifying'
        ? 'Checking the download…'
        : state === 'installing'
          ? 'Installing. Stowaway restarts in a minute or two; this page reconnects by itself.'
          : state === 'failed'
            ? status.install.error
            : null
  if (!message) return null

  const failed = Boolean(error) || state === 'failed'
  return (
    <div className={failed ? 'rounded-xl border border-danger/40 bg-danger/10 p-3 text-sm text-danger' : 'flex items-center gap-3 rounded-xl border border-line p-3 text-sm'}>
      {!failed && <LoaderCircle className="size-4 animate-spin text-accent" />}
      <span>{message}</span>
    </div>
  )
}

/** About page: the version, whether there's a newer one, a check button and the suggestion setting. */
export function UpdatesCard({ openOnLoad = false }: { openOnLoad?: boolean }) {
  const updates = useUpdates()
  const { check, setSuggest } = useUpdateActions()
  const [open, setOpen] = useState(openOnLoad)
  const status = updates.data
  if (!status) return null

  return (
    <Card>
      <div className="flex flex-wrap items-center justify-between gap-4">
        <div className="min-w-0">
          <h3 className="text-sm font-medium">Updates</h3>
          <p className="text-sm text-muted">
            {status.available ? (
              <button type="button" className="font-medium text-accent hover:underline" onClick={() => setOpen(true)}>
                Stowaway {status.available.version} is available: see what's new
              </button>
            ) : status.error ? (
              status.error
            ) : status.checkedAt ? (
              <>You have the latest version (checked {relativeTime(status.checkedAt)}).</>
            ) : (
              'Not checked yet.'
            )}
          </p>
        </div>
        <Button onClick={() => check.mutate()} disabled={check.isPending}>
          <RefreshCw className={check.isPending ? 'size-4 animate-spin' : 'size-4'} /> Check for updates
        </Button>
      </div>
      <label className="mt-3 flex items-start gap-2 text-sm">
        <input
          type="checkbox"
          checked={status.suggest}
          disabled={setSuggest.isPending}
          onChange={(e) => setSuggest.mutate(e.target.checked)}
          className="mt-0.5 size-4 accent-accent"
        />
        <span>
          Suggest new versions
          <span className="block text-xs text-muted">Stowaway asks GitHub for the latest release when it starts and once a day. It sends nothing about this computer.</span>
        </span>
      </label>
      {check.error && <p className="mt-2 text-sm text-danger">{check.error.message}</p>}
      <UpdateDialog open={open && Boolean(status.available)} onClose={() => setOpen(false)} status={status} />
    </Card>
  )
}
