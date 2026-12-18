package v1

const (
	DefaultFileChunkBytes         = 262144
	MinFileChunkBytes             = 65536
	MaxFileChunkBytes             = 524288
	DefaultFileWindowBytes        = 2097152
	MinFileWindowBytes            = 524288
	MaxFileWindowBytes            = 4194304
	DefaultFileIdleTimeoutSeconds = 60
	DefaultMaxTransferStreams     = 8
)

const (
	FileDirectionUpload   = "upload"
	FileDirectionDownload = "download"
)

func IsValidFileDirection(dir string) bool {
	return dir == FileDirectionUpload || dir == FileDirectionDownload
}

type FileOpenPayload struct {
	AgentID            string                `json:"agentId"`
	RequestID          string                `json:"requestId"`
	Direction          string                `json:"direction"`
	RemotePath         string                `json:"remotePath"`
	FileSize           int64                 `json:"fileSize"`
	ChunkSize          int                   `json:"chunkSize,omitempty"`
	WindowBytes        int                   `json:"windowBytes,omitempty"`
	Resume             bool                  `json:"resume"`
	Overwrite          bool                  `json:"overwrite"`
	ResumeOffset       int64                 `json:"resumeOffset,omitempty"`
	ResumePrefixSha256 string                `json:"resumePrefixSha256,omitempty"`
	MtimeUnixMs        int64                 `json:"mtimeUnixMs,omitempty"`
	CallerToken        string                `json:"callerToken,omitempty"`
	ClientDeviceID     string                `json:"clientDeviceId,omitempty"`
	DeviceAuthToken    string                `json:"deviceAuthToken,omitempty"`
	E2EE               *E2EEHandshakePayload `json:"e2ee,omitempty"`
}

type FileReadyPayload struct {
	RequestID          string                `json:"requestId"`
	GrantID            string                `json:"grantId,omitempty"`
	Direction          string                `json:"direction"`
	RemotePath         string                `json:"remotePath"`
	FileSize           int64                 `json:"fileSize"`
	ChunkSize          int                   `json:"chunkSize"`
	WindowBytes        int                   `json:"windowBytes"`
	ResumeOffset       int64                 `json:"resumeOffset"`
	ResumePrefixSha256 string                `json:"resumePrefixSha256,omitempty"`
	MtimeUnixMs        int64                 `json:"mtimeUnixMs,omitempty"`
	E2EE               *E2EEHandshakePayload `json:"e2ee,omitempty"`
}

type FileDonePayload struct {
	RequestID        string `json:"requestId"`
	RemotePath       string `json:"remotePath,omitempty"`
	Sha256           string `json:"sha256"`
	BytesTransferred int64  `json:"bytesTransferred"`
	TotalBytes       int64  `json:"totalBytes"`
	MtimeUnixMs      int64  `json:"mtimeUnixMs,omitempty"`
}
