CREATE TABLE booking_proposals (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    booking_id uuid NOT NULL REFERENCES bookings(id),
    attempt integer NOT NULL CHECK (attempt >= 0),
    advice jsonb NOT NULL,
    choice text CHECK (choice IN ('accepted', 'declined')),
    comment text CHECK (length(btrim(comment)) > 0 AND length(comment) <= 500),
    operator_id uuid,
    decided_at timestamptz,
    UNIQUE (booking_id, attempt),
    CHECK (num_nonnulls(choice, comment, operator_id, decided_at) IN (0, 4))
);
