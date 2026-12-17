package v1

const (
	E2EEAlgorithmX25519AES256GCM = "x25519-aes256gcm"
	E2EESaltPrefix               = "dotrack-mirror-v1:e2ee-salt"
	E2EEInfoC2A                  = "dotrack-mirror-v1:e2ee:c2a"
	E2EEInfoA2C                  = "dotrack-mirror-v1:e2ee:a2c"
	E2EEAadPrefix                = "dotrack-mirror-v1:frame"
	E2EEOverheadBytes            = 24
	E2EEMaxPlaintextLen          = MaxChunkBytes - E2EEOverheadBytes
)

type ExposedToolPayload struct {
	Name      string `json:"name"`
	Available bool   `json:"available"`
	Path      string `json:"path,omitempty"`
}

type AgentCapabilitiesPayload struct {
	PolicyMode      string               `json:"policyMode,omitempty"`
	AllowShell      bool                 `json:"allowShell"`
	AllowedCommands []string             `json:"allowedCommands,omitempty"`
	ExposedTools    []ExposedToolPayload `json:"exposedTools,omitempty"`
	SupportsE2EE    bool                 `json:"supportsE2EE"`
	RequireE2EE     bool                 `json:"requireE2EE"`
	SupportsDetach  bool                 `json:"supportsDetach"`
}

func (c *AgentCapabilitiesPayload) Clone() *AgentCapabilitiesPayload {
	if c == nil {
		return nil
	}
	cp := *c
	if len(c.AllowedCommands) > 0 {
		cp.AllowedCommands = append([]string(nil), c.AllowedCommands...)
	}
	if len(c.ExposedTools) > 0 {
		cp.ExposedTools = append([]ExposedToolPayload(nil), c.ExposedTools...)
	}
	return &cp
}

type E2EEHandshakePayload struct {
	Algorithm          string `json:"algorithm"`
	EphemeralPublicKey string `json:"ephemeralPublicKey"`
	AgentDeviceID      string `json:"agentDeviceId,omitempty"`
	AgentPublicKey     string `json:"agentPublicKey,omitempty"`
	Signature          string `json:"signature,omitempty"`
}

type JobSummary struct {
	JobID          string   `json:"jobId"`
	AgentID        string   `json:"agentId"`
	Status         string   `json:"status"`
	Argv           []string `json:"argv,omitempty"`
	Shell          bool     `json:"shell"`
	Cwd            string   `json:"cwd,omitempty"`
	PID            int      `json:"pid,omitempty"`
	ExitCode       *int     `json:"exitCode,omitempty"`
	StartedAt      string   `json:"startedAt,omitempty"`
	CompletedAt    string   `json:"completedAt,omitempty"`
	DurationMs     int64    `json:"durationMs,omitempty"`
	ClientDeviceID string   `json:"clientDeviceId,omitempty"`
	GrantID        string   `json:"grantId,omitempty"`
}

type JobControlPayload struct {
	RequestID       string `json:"requestId"`
	AgentID         string `json:"agentId"`
	Action          string `json:"action"`
	JobID           string `json:"jobId,omitempty"`
	TailBytes       int    `json:"tailBytes,omitempty"`
	CallerToken     string `json:"callerToken,omitempty"`
	ClientDeviceID  string `json:"clientDeviceId,omitempty"`
	DeviceAuthToken string `json:"deviceAuthToken,omitempty"`
}

type JobControlResultPayload struct {
	RequestID string       `json:"requestId"`
	OK        bool         `json:"ok"`
	ErrorCode string       `json:"errorCode,omitempty"`
	Message   string       `json:"message,omitempty"`
	Jobs      []JobSummary `json:"jobs,omitempty"`
	Job       *JobSummary  `json:"job,omitempty"`
	Stdout    *string      `json:"stdout,omitempty"`
	Stderr    *string      `json:"stderr,omitempty"`
	Truncated *bool        `json:"truncated,omitempty"`
}

type JobControlHTTPRequest struct {
	AgentID         string `json:"agentId"`
	Action          string `json:"action"`
	JobID           string `json:"jobId,omitempty"`
	TailBytes       int    `json:"tailBytes,omitempty"`
	CallerToken     string `json:"callerToken,omitempty"`
	ClientDeviceID  string `json:"clientDeviceId,omitempty"`
	DeviceAuthToken string `json:"deviceAuthToken,omitempty"`
}

func IsValidJobAction(action string) bool {
	switch action {
	case "list", "status", "logs", "cancel":
		return true
	default:
		return false
	}
}
