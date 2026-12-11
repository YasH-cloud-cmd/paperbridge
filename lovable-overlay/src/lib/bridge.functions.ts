import { createServerFn } from "@tanstack/react-start";
import { z } from "zod";
import { requireSupabaseAuth } from "@/integrations/supabase/auth-middleware";
import { paperPrintOrigins } from "./bridge-origins";

const digest = z.string().regex(/^[A-Za-z0-9_-]{43}$/);
const request = z.object({
  origin: z.enum(paperPrintOrigins),
  shopId: z.string().uuid(),
  installationId: z.string().uuid(),
  keyFingerprint: digest,
  challenge: z.string().regex(/^[A-F0-9]{64}$/),
  browserChallenge: digest,
  pairingHash: digest.optional(),
}).strict();

export const getBridgeSessionGrant = createServerFn({ method: "POST" })
  .middleware([requireSupabaseAuth])
  .inputValidator((input: unknown) => request.parse(input))
  .handler(async ({ data, context }) => {
    const { data: role, error: roleError } = await context.supabase
      .from("user_roles").select("role")
      .eq("user_id", context.userId).eq("role", "shopkeeper").maybeSingle();
    if (roleError || !role) throw new Error("Bridge access is restricted to shopkeepers.");
    const { data: shop, error: shopError } = await context.supabase
      .from("shops").select("id, name")
      .eq("id", data.shopId).eq("owner_id", context.userId).eq("status", "active").maybeSingle();
    if (shopError || !shop) throw new Error("Bridge access is restricted to the active shop owner.");
    const { issueBridgeSessionGrant } = await import("./bridge-session.server");
    return issueBridgeSessionGrant(data, shop);
  });
