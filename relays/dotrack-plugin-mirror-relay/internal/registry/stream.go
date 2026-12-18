package registry

import (
	"context"
	"sync"
	"sync/atomic"

	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

type StreamMessage struct {
	Type    v1.FrameType
	Flags   uint16
	Payload []byte
	Reset   *v1.StreamResetPayload
}

const (
	DefaultMaxStreamInbox = 1024
	maxRetainedInboxCap   = 256
)

type StreamHandle struct {
	ID      uint32
	session *TunnelSession

	grantID atomic.Pointer[string]

	mu        sync.Mutex
	cond      *sync.Cond
	closed    bool
	inbox     []StreamMessage
	inboxHead int
	maxInbox  int
}

func (h *StreamHandle) SetGrantID(grantID string) {
	if grantID == "" {
		return
	}
	id := grantID
	h.grantID.Store(&id)
}

func (h *StreamHandle) GrantID() string {
	if p := h.grantID.Load(); p != nil {
		return *p
	}
	return ""
}

func newStreamHandle(id uint32, session *TunnelSession, maxInbox int) *StreamHandle {
	if maxInbox <= 0 {
		maxInbox = DefaultMaxStreamInbox
	}
	h := &StreamHandle{
		ID:       id,
		session:  session,
		maxInbox: maxInbox,
	}
	h.cond = sync.NewCond(&h.mu)
	return h
}

func (h *StreamHandle) inboxLenLocked() int {
	return len(h.inbox) - h.inboxHead
}

func (h *StreamHandle) popLocked() StreamMessage {
	msg := h.inbox[h.inboxHead]
	h.inbox[h.inboxHead] = StreamMessage{}
	h.inboxHead++
	if h.inboxHead == len(h.inbox) {
		if cap(h.inbox) > maxRetainedInboxCap {
			h.inbox = nil
		} else {
			h.inbox = h.inbox[:0]
		}
		h.inboxHead = 0
	} else if h.inboxHead >= 64 && h.inboxHead*2 >= len(h.inbox) {
		remaining := copy(h.inbox, h.inbox[h.inboxHead:])
		clear(h.inbox[remaining:])
		h.inbox = h.inbox[:remaining]
		h.inboxHead = 0
	}
	return msg
}

// push appends a frame from the agent tunnel into the stream inbox.
// If the inbox has reached maxInbox, it aborts the stream with stream_overflow
// and returns false so the session can reset the remote agent stream.
func (h *StreamHandle) push(msg StreamMessage) bool {
	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return true
	}
	limit := h.maxInbox
	if limit <= 0 {
		limit = DefaultMaxStreamInbox
	}
	if h.inboxLenLocked() >= limit {
		clear(h.inbox)
		h.inbox = []StreamMessage{{
			Type:  v1.FrameStreamReset,
			Flags: v1.FlagFin,
			Reset: &v1.StreamResetPayload{
				Code:   string(v1.CodeStreamOverflow),
				Reason: "Stream inbox overflow",
			},
		}}
		h.inboxHead = 0
		h.closed = true
		h.cond.Broadcast()
		h.mu.Unlock()
		return false
	}
	h.inbox = append(h.inbox, msg)
	h.cond.Signal()
	h.mu.Unlock()
	return true
}

func (h *StreamHandle) abort(code, reason string) {
	h.mu.Lock()
	if !h.closed {
		h.inbox = append(h.inbox, StreamMessage{
			Type:  v1.FrameStreamReset,
			Flags: v1.FlagFin,
			Reset: &v1.StreamResetPayload{
				Code:   code,
				Reason: reason,
			},
		})
	}
	h.closed = true
	h.cond.Broadcast()
	h.mu.Unlock()
}

func (h *StreamHandle) Close() {
	if h.session != nil {
		h.session.removeStream(h.ID)
	}
	h.mu.Lock()
	h.closed = true
	clear(h.inbox)
	h.inbox = nil
	h.inboxHead = 0
	h.cond.Broadcast()
	h.mu.Unlock()
}

func (h *StreamHandle) Next(ctx context.Context) (StreamMessage, error) {
	stop := context.AfterFunc(ctx, func() {
		h.mu.Lock()
		h.cond.Broadcast()
		h.mu.Unlock()
	})
	defer stop()

	h.mu.Lock()
	defer h.mu.Unlock()
	for h.inboxLenLocked() == 0 {
		if h.closed {
			return StreamMessage{}, ErrStreamClosed
		}
		if err := ctx.Err(); err != nil {
			return StreamMessage{}, err
		}
		h.cond.Wait()
	}
	return h.popLocked(), nil
}

func (h *StreamHandle) SendFrame(ctx context.Context, frameType v1.FrameType, flags uint16, payload []byte) error {
	raw, err := v1.EncodeFrame(frameType, h.ID, flags, payload)
	if err != nil {
		return err
	}
	if v1.IsControlPriority(frameType, h.ID) {
		return h.session.SendControl(ctx, raw)
	}
	return h.session.SendData(ctx, raw)
}

func (h *StreamHandle) SendControl(ctx context.Context, frameBytes []byte) error {
	return h.session.SendControl(ctx, frameBytes)
}

func (h *StreamHandle) SendData(ctx context.Context, frameBytes []byte) error {
	return h.session.SendData(ctx, frameBytes)
}

func (h *StreamHandle) TrySendReset(code, reason string) bool {
	if h.session == nil {
		return false
	}
	resetBytes, err := v1.EncodeJSONFrame(v1.FrameStreamReset, h.ID, v1.FlagFin, v1.StreamResetPayload{
		Code:   code,
		Reason: reason,
	})
	if err != nil {
		return false
	}
	return h.session.trySendControl(resetBytes)
}
