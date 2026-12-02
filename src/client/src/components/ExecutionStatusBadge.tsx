import type { ReactNode } from "react"
import { AlertTriangle, CheckCircle2, Clock, Loader2, X } from "lucide-react"

interface ExecutionStatusBadgeProps {
  status?: string | null
  endDateTime?: string | null
  errorCount?: number
  size?: "sm" | "md"
}

export function isTerminalExecutionStatus(status?: string | null): boolean {
  return (
    status === "Completed" ||
    status === "CompletedWithErrors" ||
    status === "Interrupted" ||
    status === "Finished"
  )
}

export function ExecutionStatusBadge({
  status,
  endDateTime,
  errorCount = 0,
  size = "sm",
}: ExecutionStatusBadgeProps) {
  const iconClass = size === "md" ? "h-5 w-5" : "h-4 w-4"
  const resolvedStatus = status || (endDateTime ? "Completed" : "Running")

  let icon: ReactNode
  let color: string
  let text: string

  switch (resolvedStatus) {
    case "Starting":
      icon = <Loader2 className={`${iconClass} animate-spin`} />
      color = "text-blue-600 dark:text-blue-400"
      text = "Starting..."
      break
    case "Analyzing":
      icon = <Loader2 className={`${iconClass} animate-spin`} />
      color = "text-yellow-600 dark:text-yellow-400"
      text = "Analyzing Directory Structure"
      break
    case "Copying":
      icon = <Loader2 className={`${iconClass} animate-spin`} />
      color = "text-orange-600 dark:text-orange-400"
      text = "Copying Files"
      break
    case "Finalizing":
      icon = <Loader2 className={`${iconClass} animate-spin`} />
      color = "text-purple-600 dark:text-purple-400"
      text = "Finalizing Backup"
      break
    case "Running":
      icon = <Clock className={iconClass} />
      color = "text-blue-600 dark:text-blue-400"
      text = "Running"
      break
    case "Completed":
    case "Finished":
      icon = <CheckCircle2 className={iconClass} />
      color = "text-green-600 dark:text-green-400"
      text = "Completed"
      break
    case "CompletedWithErrors":
      icon = <AlertTriangle className={iconClass} />
      color = "text-amber-600 dark:text-amber-400"
      text = errorCount > 0 ? `Completed with Errors (${errorCount})` : "Completed with Errors"
      break
    case "Interrupted":
      icon = <X className={iconClass} />
      color = "text-red-600 dark:text-red-400"
      text = "Interrupted"
      break
    default:
      icon = <Clock className={iconClass} />
      color = "text-gray-600 dark:text-gray-400"
      text = "Unknown"
      break
  }

  return (
    <span
      className={`flex items-center gap-1.5 ${color} ${size === "md" ? "font-semibold" : ""}`}
    >
      {icon}
      <span>{text}</span>
    </span>
  )
}
