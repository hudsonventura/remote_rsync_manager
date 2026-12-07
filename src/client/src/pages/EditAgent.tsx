import { useState, useEffect } from "react"
import { useNavigate, useParams } from "react-router-dom"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Label } from "@/components/ui/label"
import { ArrowLeft, RefreshCw, Trash2, Copy, Check } from "lucide-react"
import { apiGet, apiPut, apiPost, apiDelete } from "@/lib/api"
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
  AlertDialogTrigger,
} from "@/components/ui/alert-dialog"

interface Agent {
  id: string
  name: string
  hostname: string
  rsyncUser?: string | null
  rsyncPort?: number
  rsyncSshKey?: string | null
}

export function EditAgent() {
  const navigate = useNavigate()
  const { id } = useParams()
  const [name, setName] = useState("")
  const [hostname, setHostname] = useState("")
  const [rsyncUser, setRsyncUser] = useState("")
  const [rsyncPort, setRsyncPort] = useState("22")
  const [rsyncSshKey, setRsyncSshKey] = useState("")
  const [isLoading, setIsLoading] = useState(false)
  const [isLoadingData, setIsLoadingData] = useState(true)
  const [isValidating, setIsValidating] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [validationMessage, setValidationMessage] = useState<string | null>(null)
  const [validationError, setValidationError] = useState<string | null>(null)
  const [copiedCommand, setCopiedCommand] = useState(false)

  const sshKeyCommand = `mkdir -p ~/.ssh && chmod 700 ~/.ssh && \\
touch ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys && \\
rm -f ~/.ssh/remote_rsync_manager ~/.ssh/remote_rsync_manager.pub && \\
sed -i '/remote_rsync_manager/d' ~/.ssh/authorized_keys && \\
ssh-keygen -t ed25519 -C "remote_rsync_manager" -f ~/.ssh/remote_rsync_manager -N "" && \\
cat ~/.ssh/remote_rsync_manager.pub >> ~/.ssh/authorized_keys && \\
cat ~/.ssh/remote_rsync_manager`

  const handleCopyCommand = async () => {
    try {
      await navigator.clipboard.writeText(sshKeyCommand)
      setCopiedCommand(true)
      setTimeout(() => setCopiedCommand(false), 2000)
    } catch (err) {
      console.error("Failed to copy commands:", err)
    }
  }

  useEffect(() => {
    const fetchAgent = async () => {
      if (!id) {
        setError("Agent ID is required")
        setIsLoadingData(false)
        return
      }

      setIsLoadingData(true)
      setError(null)

      try {
        const token = sessionStorage.getItem("token")
        if (!token) {
          navigate("/login")
          return
        }

        const agentData: Agent = await apiGet<Agent>(`/api/agent/${id}`)
        setName(agentData.name)
        setHostname(agentData.hostname)
        setRsyncUser(agentData.rsyncUser || "")
        setRsyncPort(agentData.rsyncPort?.toString() || "22")
        setRsyncSshKey(agentData.rsyncSshKey || "")
      } catch (err) {
        setError(err instanceof Error ? err.message : "An error occurred")
      } finally {
        setIsLoadingData(false)
      }
    }

    fetchAgent()
  }, [id, navigate])

  const handleSubmit = async (e: React.FormEvent<HTMLFormElement>) => {
    e.preventDefault()
    setError(null)
    setValidationMessage(null)
    setValidationError(null)
    setIsLoading(true)

      try {
        const token = sessionStorage.getItem("token")
        if (!token) {
          navigate("/login")
          return
        }

        if (!id) {
          setError("Agent ID is required")
          setIsLoading(false)
          return
        }

        await apiPut(`/api/agent/${id}`, {
          name: name.trim(),
          hostname: hostname.trim(),
          rsyncUser: rsyncUser.trim() || null,
          rsyncPort: rsyncPort ? parseInt(rsyncPort, 10) : null,
          rsyncSshKey: rsyncSshKey.trim() || null,
        })

      // Redirect back to agents list
      navigate("/agents")
    } catch (err) {
      if (err instanceof TypeError && err.message === "Failed to fetch") {
        setError("Unable to connect to the server. Please make sure the backend is running.")
      } else {
        setError(err instanceof Error ? err.message : "An error occurred")
      }
    } finally {
      setIsLoading(false)
    }
  }

  const handleRevalidate = async () => {
    if (!id) {
      setValidationError("Agent ID is required")
      return
    }

    if (!hostname.trim()) {
      setValidationError("Hostname is required to validate the connection")
      setValidationMessage(null)
      return
    }

    if (!rsyncSshKey.trim()) {
      setValidationError("SSH private key is required to validate the connection")
      setValidationMessage(null)
      return
    }

    setIsValidating(true)
    setValidationMessage(null)
    setValidationError(null)
    setError(null)

    try {
      const token = sessionStorage.getItem("token")
      if (!token) {
        navigate("/login")
        return
      }

      const result = await apiPost<{ 
        message: string; 
        hostname: string;
        hasSshKey?: boolean;
        rsyncUser?: string;
        rsyncPort?: number;
        usingExistingKey?: boolean;
      }>(
        `/api/agent/${id}/validate`,
        {
          hostname: hostname.trim(),
          rsyncUser: rsyncUser.trim() || null,
          rsyncPort: rsyncPort ? parseInt(rsyncPort, 10) || 22 : 22,
          rsyncSshKey: rsyncSshKey.trim(),
        }
      )
      
      const keyStatusNote = result.usingExistingKey === false
        ? " (using new key — click Save Changes to persist)"
        : ""
      setValidationMessage(`✓ ${result.message}${keyStatusNote}`)
      setValidationError(null)
    } catch (err: any) {
      if (err instanceof TypeError && err.message === "Failed to fetch") {
        setValidationError("Unable to connect to the server. Please make sure the backend is running.")
      } else {
        // The apiPost helper already extracts the error message from the response
        // so err.message should contain the message from the API
        let errorMessage = "An error occurred during validation"
        
        if (err?.message) {
          errorMessage = err.message
        } else if (typeof err === 'string') {
          errorMessage = err
        }
        
        // Format multi-line error messages for better display
        setValidationError(errorMessage)
      }
      setValidationMessage(null)
    } finally {
      setIsValidating(false)
    }
  }

  const handleDelete = async () => {
    if (!id) {
      setError("Agent ID is required")
      return
    }

    try {
      const token = sessionStorage.getItem("token")
      if (!token) {
        navigate("/login")
        return
      }

      await apiDelete(`/api/agent/${id}`)
      // Redirect to agents list after deletion
      navigate("/agents")
    } catch (err) {
      if (err instanceof TypeError && err.message === "Failed to fetch") {
        setError("Unable to connect to the server. Please make sure the backend is running.")
      } else {
        setError(err instanceof Error ? err.message : "An error occurred while deleting the agent")
      }
    }
  }


  if (isLoadingData) {
    return (
      <div className="space-y-6">
        <div className="flex items-center gap-4">
          <Button variant="outline" onClick={() => navigate("/agents")}>
            <ArrowLeft className="h-4 w-4 mr-2" />
            Back
          </Button>
        </div>
        <div className="rounded-lg border bg-card p-6 shadow-sm">
          <p className="text-muted-foreground">Loading agent...</p>
        </div>
      </div>
    )
  }

  return (
    <div className="space-y-6">
      <div className="flex items-center justify-between">
        <div className="flex items-center gap-4">
          <Button variant="outline" onClick={() => navigate("/agents")}>
            <ArrowLeft className="h-4 w-4 mr-2" />
            Back
          </Button>
          <div>
            <h1 className="text-3xl font-bold">Edit Agent</h1>
            <p className="text-muted-foreground mt-2">
              Update the agent name, hostname, and rsync/SSH connection details
            </p>
          </div>
        </div>
      </div>

      {error && (
        <div className="rounded-md bg-destructive/15 p-3 text-sm text-destructive whitespace-pre-line">
          {error}
        </div>
      )}

      <div className="rounded-lg border bg-card p-6 shadow-sm max-w-3xl">
        <form onSubmit={handleSubmit} className="space-y-6">
          <div className="space-y-2">
            <Label htmlFor="name">Name *</Label>
            <Input
              id="name"
              type="text"
              placeholder="New Agent"
              value={name}
              onChange={(e) => setName(e.target.value)}
              required
              disabled={isLoading}
            />
            <p className="text-sm text-muted-foreground">
              A friendly name to identify this agent
            </p>
          </div>

          <div className="space-y-2">
            <Label htmlFor="hostname">Hostname *</Label>
            <Input
              id="hostname"
              type="text"
              placeholder="agent.example.com"
              value={hostname}
              onChange={(e) => setHostname(e.target.value)}
              required
              disabled={isLoading}
            />
            <p className="text-sm text-muted-foreground">
              The hostname or address of the agent
            </p>
          </div>

          <div className="space-y-2">
            <Label htmlFor="rsyncUser">Rsync/SSH User</Label>
            <Input
              id="rsyncUser"
              type="text"
              placeholder="username"
              value={rsyncUser}
              onChange={(e) => setRsyncUser(e.target.value)}
              disabled={isLoading}
            />
            <p className="text-sm text-muted-foreground">
              SSH username for rsync connections (optional)
            </p>
          </div>

          <div className="space-y-2">
            <Label htmlFor="rsyncPort">Rsync/SSH Port</Label>
            <Input
              id="rsyncPort"
              type="number"
              placeholder="22"
              value={rsyncPort}
              onChange={(e) => setRsyncPort(e.target.value)}
              disabled={isLoading}
              min="1"
              max="65535"
            />
            <p className="text-sm text-muted-foreground">
              SSH port for rsync connections (default: 22)
            </p>
          </div>

          <div className="space-y-2">
            <div className="flex items-center justify-between">
              <Label htmlFor="rsyncSshKey">SSH Private Key</Label>
              {rsyncSshKey && (
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  onClick={() => {
                    const textarea = document.getElementById("rsyncSshKey") as HTMLTextAreaElement;
                    if (textarea) {
                      textarea.select();
                      navigator.clipboard.writeText(rsyncSshKey);
                    }
                  }}
                  className="text-xs"
                >
                  <Copy className="h-3 w-3 mr-1" />
                  Copy
                </Button>
              )}
            </div>
            <textarea
              id="rsyncSshKey"
              placeholder="-----BEGIN OPENSSH PRIVATE KEY-----&#10;...&#10;-----END OPENSSH PRIVATE KEY-----"
              value={rsyncSshKey}
              onChange={(e) => setRsyncSshKey(e.target.value)}
              disabled={isLoading}
              rows={6}
              className="flex min-h-[80px] w-full rounded-md border border-input bg-background px-3 py-2 text-sm ring-offset-background placeholder:text-muted-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:opacity-50 font-mono text-xs"
            />
            <p className="text-sm text-muted-foreground">
              Paste your SSH private key content here (optional). The key will be stored securely and used for rsync authentication.
            </p>
            {rsyncSshKey && (
              <p className="text-xs text-muted-foreground">
                Key length: {rsyncSshKey.length} characters
              </p>
            )}
          </div>

          {/* SSH Key Generation / Renewal */}
          <div className="space-y-2">
            <div className="flex items-center justify-between">
              <Label>Generate / Renew SSH Key</Label>
              <Button
                type="button"
                variant="ghost"
                size="sm"
                onClick={handleCopyCommand}
                className="text-xs"
              >
                {copiedCommand ? (
                  <>
                    <Check className="h-3.5 w-3.5 mr-1 text-green-600 dark:text-green-400" />
                    Copied
                  </>
                ) : (
                  <>
                    <Copy className="h-3.5 w-3.5 mr-1" />
                    Copy
                  </>
                )}
              </Button>
            </div>
            <pre className="rounded-md border bg-muted p-4 text-sm font-mono overflow-x-auto">
              <code className="whitespace-pre">
                {sshKeyCommand}
              </code>
            </pre>
            <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3 pt-1">
              <p className="text-sm text-muted-foreground">
                Run this command on the remote agent machine to generate or renew an SSH key pair. It will automatically clean old keys from this manager, register the new public key, and output the private key to paste above.
              </p>
              <Button
                type="button"
                variant="outline"
                size="sm"
                onClick={handleCopyCommand}
                className="shrink-0 self-start sm:self-auto"
              >
                {copiedCommand ? (
                  <>
                    <Check className="h-4 w-4 mr-2 text-green-600 dark:text-green-400" />
                    Copied
                  </>
                ) : (
                  <>
                    <Copy className="h-4 w-4 mr-2" />
                    Copy Command
                  </>
                )}
              </Button>
            </div>
          </div>

          <div className="space-y-4">
            <div className="flex flex-wrap items-center gap-4">
              <Button type="submit" disabled={isLoading || isValidating}>
                {isLoading ? "Saving..." : "Save Changes"}
              </Button>
              <Button
                type="button"
                variant="outline"
                onClick={handleRevalidate}
                disabled={isLoading || isValidating}
              >
                <RefreshCw className={`h-4 w-4 mr-2 ${isValidating ? "animate-spin" : ""}`} />
                {isValidating ? "Validating..." : "Revalidate Connection"}
              </Button>
              <AlertDialog>
                <AlertDialogTrigger asChild>
                  <Button
                    type="button"
                    variant="outline"
                    disabled={isLoading || isValidating}
                    className="text-destructive hover:text-destructive"
                  >
                    <Trash2 className="h-4 w-4 mr-2" />
                    Delete
                  </Button>
                </AlertDialogTrigger>
                <AlertDialogContent>
                  <AlertDialogHeader>
                    <AlertDialogTitle>Are you sure?</AlertDialogTitle>
                    <AlertDialogDescription>
                      This action cannot be undone. This will permanently delete the agent
                      <strong> {name}</strong> and all of its backup plans.
                    </AlertDialogDescription>
                  </AlertDialogHeader>
                  <AlertDialogFooter>
                    <AlertDialogCancel>Cancel</AlertDialogCancel>
                    <AlertDialogAction
                      onClick={handleDelete}
                      className="bg-destructive text-destructive-foreground hover:bg-destructive/90"
                    >
                      Delete
                    </AlertDialogAction>
                  </AlertDialogFooter>
                </AlertDialogContent>
              </AlertDialog>
              <Button
                type="button"
                variant="outline"
                onClick={() => navigate("/agents")}
                disabled={isLoading || isValidating}
              >
                Cancel
              </Button>
            </div>

            {validationMessage && (
              <div className="rounded-md bg-green-500/15 p-3 text-sm text-green-600 dark:text-green-400 max-w-md">
                {validationMessage}
              </div>
            )}

            {validationError && (
              <div className="rounded-md bg-destructive/15 p-3 text-sm text-destructive max-w-md whitespace-pre-line">
                {validationError}
              </div>
            )}
          </div>
        </form>
      </div>
    </div>
  )
}

