import type { NextConfig } from "next";

const nextConfig: NextConfig = {
  images: {
    remotePatterns: [
      {
        protocol: "http",
        hostname: "localhost",
        pathname: "/**",
      },
      {
        protocol: "http",
        hostname: "127.0.0.1",
        pathname: "/**",
      },
      {
        protocol: "https",
        hostname: "**.phukhuong.io.vn",
        pathname: "/**",
      },
      {
        protocol: "https",
        hostname: "images.unsplash.com",
        pathname: "/**",
      },
    ],
  },
  async rewrites() {
    return [
      {
        source: "/api/products/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/products/:path*`,
      },
      {
        source: "/api/categories/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/categories/:path*`,
      },
      {
        source: "/api/orders/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/orders/:path*`,
      },
      {
        source: "/api/customrequests/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/customrequests/:path*`,
      },
      {
        source: "/api/auth/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/auth/:path*`,
      },
      {
        source: "/api/credits/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/credits/:path*`,
      },
      {
        source: "/api/admin/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/admin/:path*`,
      },
      {
        source: "/api/uploads/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/uploads/:path*`,
      },
      {
        source: "/api/payments/:path*",
        destination: `${process.env.INTERNAL_API_URL || "http://backend:8080"}/api/payments/:path*`,
      },
    ];
  },
};

export default nextConfig;
