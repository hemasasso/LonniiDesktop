-- ============================================================================
-- Lonnii Desktop - automatic WhatsApp payment reminders, per client
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 041.
--
-- clients.rappel_auto: ticked in Clients, the client gets the automatic WhatsApp
--   reminders while they owe, when the shop has them switched on. FALSE for all
--   existing clients: nobody is reminded until the shop ticks them.
-- ============================================================================

BEGIN;

ALTER TABLE clients ADD COLUMN IF NOT EXISTS rappel_auto BOOLEAN NOT NULL DEFAULT FALSE;

COMMIT;
