CREATE TABLE schema_versions(version text PRIMARY KEY);
CREATE TABLE bookings (
    id uuid PRIMARY KEY,
    snapshot jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE booking_history (
    seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    booking_id uuid NOT NULL REFERENCES bookings,
    status text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE creation_keys (
    owner_id uuid NOT NULL, key text NOT NULL, booking_id uuid NOT NULL REFERENCES bookings,
    expires_at timestamptz NOT NULL DEFAULT (clock_timestamp() + interval '24 hours'),
    PRIMARY KEY(owner_id,key)
);
