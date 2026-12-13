CREATE TABLE notification_outbox (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    booking_id uuid NOT NULL REFERENCES bookings,
    user_id uuid NOT NULL,
    event text NOT NULL CHECK (event IN ('confirmed','rejected','cancelled','expired')),
    reason text,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    started_at timestamptz,
    outcome text,
    attempts integer NOT NULL DEFAULT 0,
    UNIQUE (booking_id, event)
);
CREATE INDEX notification_pending ON notification_outbox(created_at, id) WHERE outcome IS NULL;
