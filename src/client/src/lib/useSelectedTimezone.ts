import { useEffect, useState } from "react"

/**
 * Tracks the currently selected timezone from sessionStorage and navbar timezoneChanged events.
 */
export function useSelectedTimezone(): string {
  const [timezone, setTimezone] = useState<string>(
    () => sessionStorage.getItem("selectedTimezone") || "UTC"
  )

  useEffect(() => {
    const handleTimezoneChange = (event: CustomEvent<string>) => {
      setTimezone(event.detail || "UTC")
    }

    window.addEventListener("timezoneChanged", handleTimezoneChange as EventListener)

    const saved = sessionStorage.getItem("selectedTimezone")
    if (saved) {
      setTimezone(saved)
    }

    return () => {
      window.removeEventListener("timezoneChanged", handleTimezoneChange as EventListener)
    }
  }, [])

  return timezone
}
