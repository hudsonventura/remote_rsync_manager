import { CheckCircle2, Clock } from "lucide-react"
import { formatDateTimeWithTimezone } from "@/components/TimezoneSelector"
import { useSelectedTimezone } from "@/lib/useSelectedTimezone"

interface LastSuccessfulBackupInfoProps {
  dateTime?: string | null
  className?: string
}

export function LastSuccessfulBackupInfo({
  dateTime,
  className = "",
}: LastSuccessfulBackupInfoProps) {
  const timezone = useSelectedTimezone()

  if (!dateTime) {
    return (
      <div className={`flex items-center gap-1.5 text-xs text-muted-foreground ${className}`}>
        <Clock className="h-3.5 w-3.5 shrink-0" />
        <span>
          <span className="font-medium">Last successful backup:</span> Never
        </span>
      </div>
    )
  }

  return (
    <div className={`flex items-center gap-1.5 text-xs text-muted-foreground ${className}`}>
      <CheckCircle2 className="h-3.5 w-3.5 shrink-0 text-green-600 dark:text-green-400" />
      <span>
        <span className="font-medium text-foreground">Last successful backup:</span>{" "}
        {formatDateTimeWithTimezone(dateTime, timezone)}
      </span>
    </div>
  )
}
