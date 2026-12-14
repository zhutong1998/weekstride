import Foundation

struct LocalAPICapabilities: Encodable {
    let name = "WeekStride"
    let apiVersion = 1
    let authentication = "Bearer token required except for static GET / help; loopback only; enable and copy the token in Settings."
    let dates = "ISO 8601 with time zone. Deletion snapshots and backup envelope.data use the native data.json numeric date format and must retain exact timestamps."
    let projectLogSteps = "stepRecordedAt aligns with steps. Each element is an ISO 8601 timestamp or null. Send both arrays when editing timed steps."
    let projectLogExport = "Choose format=txt|xlsx|docx. Use period=today (default), thisWeek, lastWeek or thisMonth, or supply from and to as inclusive local YYYY-MM-DD dates or ISO 8601 timestamps (exclusive end). Filters use endedAt."
    let limits = ["headerBytes": 16 * 1024, "jsonBodyBytes": 64 * 1024,
                  "fileRequestBytes": 32 * 1024 * 1024, "decodedFileBytes": 16 * 1024 * 1024,
                  "fileResponseBytes": 16 * 1024 * 1024]
    let routes = [
        "GET /health", "GET /v1", "GET /v1/capabilities",
        "GET,POST /v1/projects", "GET,PATCH,DELETE /v1/projects/{projectID}",
        "GET,PATCH /v1/projects/{projectID}/view",
        "GET,POST /v1/projects/{projectID}/members",
        "GET,PATCH,DELETE /v1/projects/{projectID}/members/{memberID}",
        "GET,POST /v1/projects/{projectID}/logs",
        "GET /v1/projects/{projectID}/logs/export",
        "GET,PATCH,DELETE /v1/projects/{projectID}/logs/{logID}",
        "GET,POST /v1/tags", "GET,PATCH,DELETE /v1/tags/{tagID}",
        "GET,PATCH /v1/tags/{tagID}/view",
        "GET,POST /v1/tasks", "GET,PATCH,DELETE /v1/tasks/{taskID}",
        "POST /v1/tasks/restore", "POST /v1/tasks/{taskID}/plan",
        "POST /v1/tasks/{taskID}/complete", "POST /v1/tasks/{taskID}/reopen",
        "PATCH /v1/tasks/{taskID}/completion-date",
        "GET,POST /v1/tasks/{taskID}/subtasks", "GET,PATCH,DELETE /v1/tasks/{taskID}/subtasks/{subtaskID}",
        "POST /v1/tasks/{taskID}/subtasks/{subtaskID}/complete",
        "POST /v1/tasks/{taskID}/subtasks/{subtaskID}/reopen",
        "PATCH /v1/tasks/{taskID}/subtasks/{subtaskID}/completion-date",
        "GET,POST /v1/tasks/{taskID}/attachments",
        "GET,DELETE /v1/tasks/{taskID}/attachments/{attachmentID}",
        "GET /v1/tasks/{taskID}/attachments/{attachmentID}/content",
        "GET,PATCH /v1/settings", "GET /v1/settings/status",
        "POST /v1/settings/api/disable", "POST /v1/settings/api/rotate-token",
        "GET,POST /v1/backups", "GET,DELETE /v1/backups/{backupID}",
        "POST /v1/backups/import", "POST /v1/backups/{backupID}/restore"
    ]
    let systemActions = "Notification permission and API bootstrap require the app UI. API token rotation requires copying the new token in Settings."
}
