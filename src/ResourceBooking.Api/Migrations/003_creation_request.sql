-- Jobs created before P7 have no recorded HTTP request.
ALTER TABLE bookings ADD COLUMN creation_request_id uuid;
