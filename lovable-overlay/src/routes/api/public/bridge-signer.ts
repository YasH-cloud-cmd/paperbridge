import { createFileRoute } from "@tanstack/react-router";

export const Route = createFileRoute("/api/public/bridge-signer")({
  server: {
    handlers: {
      GET: async () => {
        const { publishedBridgeSigner } = await import("@/lib/bridge-session.server");
        try {
          return Response.json(publishedBridgeSigner(), { headers: { "Cache-Control": "public, max-age=60" } });
        } catch {
          return Response.json({ error: "Bridge pairing is unavailable." }, {
            status: 503, headers: { "Cache-Control": "no-store" },
          });
        }
      },
    },
  },
});
